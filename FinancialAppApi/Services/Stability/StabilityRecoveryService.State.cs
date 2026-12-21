using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Stability;

public partial class StabilityRecoveryService
{
    /// <summary>
    /// The authoritative live fund balance for the income path.
    /// <para>
    /// <c>excludeTransactionId</c> drops that transaction and the <c>-split-*</c> children it
    /// generated, so re-saving an existing salary is measured against the fund without its own
    /// previous contribution rather than on top of it.
    /// </para>
    /// </summary>
    public async Task<StabilityState> GetStabilityStateAsync(
        FinancialSetting setting,
        DateOnly transactionDate,
        string? excludeTransactionId = null,
        CancellationToken cancellationToken = default)
    {
        var cycle = await ReplayCycleAsync(
            setting, transactionDate, excludeTransactionId, requireObligationDetail: false, cancellationToken);
        return new StabilityState(
            cycle.CurrentBalance,
            cycle.Target,
            cycle.Replay.Outstanding,
            cycle.Year,
            cycle.MonthIndex);
    }

    /// <summary>
    /// The IOU as it stands on <paramref name="date"/>: what each open withdrawal still owes and what
    /// that date's cycle asks for. Read-only over user records; like the dashboard, it may rebuild
    /// the derived cycle cache when withdrawal detail is incomplete.
    /// </summary>
    public async Task<StabilityRecoverySchedule> GetRecoveryScheduleAsync(
        FinancialSetting setting,
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var cycle = await ReplayCycleAsync(setting, date, null, requireObligationDetail: true, cancellationToken);
        var cycleKey = StabilityIouPlanner.CycleKey(cycle.Year, cycle.MonthIndex);
        var entries = BuildIouEntries(cycle.Opening, cycle.Replay, setting.CycleDay);
        var plan = StabilityIouPlanner.Compute(cycleKey, cycle.Replay.RepaidThisRun, entries);
        return new StabilityRecoverySchedule(
            cycleKey, cycle.CurrentBalance, cycle.Target, cycle.Replay.Outstanding, entries, plan, cycle.Replay.ClearedAtTarget);
    }

    /// <summary>
    /// The withdrawals the IOU lists, oldest first: every one still owing, plus any put back in full
    /// during this cycle so the list can say so once. What each owed when the cycle opened comes from
    /// the opening snapshot; one taken out during the cycle owed its whole amount. Once the fund has
    /// reached its target this cycle, everything owed before then is settled and what went back is
    /// reset, so only withdrawals still owing remain: a settled one would otherwise keep charging its
    /// share against money that no longer counts.
    /// </summary>
    internal static List<StabilityIouEntry> BuildIouEntries(ReloadState opening, ReloadState replay, int cycleDay)
    {
        var atStart = (opening.Obligations ?? [])
            .GroupBy(obligation => obligation.TransactionId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().RemainingAmount, StringComparer.Ordinal);
        return (replay.Obligations ?? [])
            .Where(obligation => obligation.Date.HasValue)
            .Select(obligation =>
            {
                var date = obligation.Date!.Value;
                var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(date, cycleDay);
                var remainingAtStart = atStart.TryGetValue(obligation.TransactionId, out var carried)
                    ? carried
                    : obligation.OriginalAmount;
                return new StabilityIouEntry(
                    obligation.TransactionId,
                    StabilityIouPlanner.CycleKey(year, monthIndex),
                    obligation.OriginalAmount,
                    remainingAtStart,
                    obligation.RemainingAmount,
                    obligation.RepaymentCycles);
            })
            .Where(entry => entry.Remaining > 0m || (!replay.ReachedTargetThisRun && entry.RemainingAtStart > 0m))
            .ToList();
    }

    /// <summary>Only withdrawals that still owe money carry into the next cycle's snapshot.</summary>
    internal static bool CarriesIntoNextCycle(ReloadObligation obligation) => obligation.RemainingAmount > 0m;

    private sealed record CycleReplay(int Year, int MonthIndex, decimal CurrentBalance, decimal Target, ReloadState Opening, ReloadState Replay);

    // The fund's balance and reload queue through the cycle containing `date`, replayed from the
    // previous cycle's snapshot. `excludeTransactionId` drops that transaction and its generated
    // `-split-*` children.
    private async Task<CycleReplay> ReplayCycleAsync(
        FinancialSetting setting,
        DateOnly date,
        string? excludeTransactionId,
        bool requireObligationDetail,
        CancellationToken cancellationToken)
    {
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
            date, setting.CycleDay);
        var planRevisions = await _planRevisionService.GetAsync(setting, cancellationToken);

        await _cycleBalanceService.EnsureComputedThroughAsync(
            year, monthIndex, setting.CycleDay, cancellationToken);

        var (_, _, openingStability, _) = await _cycleBalanceService.GetOpeningBalanceAsync(
            year, monthIndex, setting.CycleDay, cancellationToken);

        var (start, end, _) = CategoryAttributionService.GetCycleRange(year, monthIndex, setting.CycleDay);
        var startDate = TransactionDate.StartOfDate(DateOnly.FromDateTime(start));
        var endExclusive = TransactionDate.ExclusiveEndOfDate(DateOnly.FromDateTime(end));

        if (!string.IsNullOrEmpty(excludeTransactionId))
        {
            // A salary being moved into this cycle from an earlier one is still inside the opening
            // balance at its old date. Measuring against the fund "without itself" has to take it
            // out of the opening too, or its old share eats its own target headroom.
            var childPrefix = $"{excludeTransactionId}-split-";
            var earlier = await _context.Transactions
                .AsNoTracking()
                .Where(transaction => transaction.Date < startDate
                    && (transaction.Id == excludeTransactionId || transaction.Id.StartsWith(childPrefix)))
                .ToListAsync(cancellationToken);
            openingStability -= earlier.Sum(transaction =>
                CategoryAttributionService.GetCategoryAmount(transaction, Stability));
        }

        var query = _context.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.Date >= startDate && transaction.Date < endExclusive);

        if (!string.IsNullOrEmpty(excludeTransactionId))
        {
            var childPrefix = $"{excludeTransactionId}-split-";
            query = query.Where(transaction =>
                transaction.Id != excludeTransactionId && !transaction.Id.StartsWith(childPrefix));
        }

        var cycleTxs = await query.ToListAsync(cancellationToken);
        var net = cycleTxs.Sum(transaction => CategoryAttributionService.GetCategoryAmount(transaction, Stability));

        var currentBalance = openingStability + net;
        var openingReload = await LoadOpeningReloadAsync(
            year, monthIndex, setting.CycleDay, cancellationToken, rebuildIncompleteDetail: requireObligationDetail);
        var replay = StabilityReloadLedger.Replay(
            openingReload,
            openingStability,
            StabilityPlanRevisionService.PointsForCycle(planRevisions, start, end, _financialClock),
            StabilityReloadLedger.DescribeAll(cycleTxs));

        return new CycleReplay(
            year,
            monthIndex,
            currentBalance,
            StabilityPlanRevisionService.At(
                planRevisions,
                _financialClock.UtcAtStartOfDay(date.AddDays(1)).AddTicks(-1)).TargetStabilityFund,
            openingReload,
            replay);
    }

    public Task<StabilityState> GetStabilityStateAsync(
        FinancialSetting setting,
        string? excludeTransactionId = null,
        CancellationToken cancellationToken = default) =>
        GetStabilityStateAsync(setting, _financialClock.Today, excludeTransactionId, cancellationToken);

    /// <summary>
    /// What active savings goals already earmark plus still need this cycle. Goals claim their
    /// eligible bucket, so a proportional top-up that ignored them would have two features quietly
    /// claiming the same money -- and the deadline-bound one would lose. Uses the goals' own pacing rather than a
    /// second implementation of it.
    /// <para>
    /// Answers zero for any cycle but the current one. A goal's pace is measured from today's
    /// deadline distance and its tally is keyed to the live cycle, so asking it about a cycle that
    /// has already closed reports a commitment that cannot still be owed. Only the current cycle
    /// can offer a top-up in the first place, so the figure has no reader there anyway.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyDictionary<string, decimal>> GetGoalCommitmentsAsync(
        int year,
        int monthIndex,
        int cycleDay,
        CancellationToken cancellationToken)
    {
        var (currentYear, currentMonth) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
            _financialClock.Today, cycleDay);
        if (year != currentYear || monthIndex != currentMonth) return new Dictionary<string, decimal>();

        // A commitment may draw on any bucket, so each bucket's floor counts only its own goals.
        var active = await _context.SavingsGoals
            .AsNoTracking()
            .Where(goal => goal.Status == SavingsGoalStatus.Active)
            .ToListAsync(cancellationToken);
        var cycleKey = StabilityIouPlanner.CycleKey(currentYear, currentMonth);

        return active
            .GroupBy(goal => goal.FundingBucket, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(goal => goal.EarmarkedAmount + SavingsGoals.SavingsGoalPacing
                    .ComputePace(goal, _financialClock.Today, cycleDay, cycleKey).OutstandingThisCycle),
                StringComparer.Ordinal);
    }

    /// <summary>
    /// The proportional split of a top-up across the three contributing buckets. Excludes any
    /// bucket set to 0%, which cannot give up a share it never receives.
    /// </summary>
    private static IReadOnlyList<StabilityRecoveryDrawDto> BuildSuggestedDraws(FinancialSetting setting)
    {
        var buckets = new[]
        {
            ("Essentials", setting.EssentialsAlloc),
            ("Growth", setting.GrowthAlloc),
            ("Rewards", setting.RewardsAlloc)
        }.Where(bucket => bucket.Item2 > 0m).ToList();

        var total = buckets.Sum(bucket => bucket.Item2);
        if (total <= 0m) return Array.Empty<StabilityRecoveryDrawDto>();

        // Rounded, with the drift pushed onto the largest share, so the three sum to exactly 1.
        // An allocation like 0.50/0.85 is a repeating decimal, and the client multiplies these by
        // an income amount -- unrounded, the parts would not add up to the whole it was given.
        var draws = buckets
            .Select(bucket => new StabilityRecoveryDrawDto(
                bucket.Item1,
                Math.Round(bucket.Item2 / total, 6, MidpointRounding.AwayFromZero)))
            .ToList();

        var largest = 0;
        for (var i = 1; i < draws.Count; i++)
        {
            if (draws[i].Share > draws[largest].Share) largest = i;
        }
        draws[largest] = draws[largest] with { Share = draws[largest].Share + (1m - draws.Sum(draw => draw.Share)) };
        return draws;
    }
}
