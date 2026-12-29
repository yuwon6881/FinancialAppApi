using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Stability;

/// <summary>One contributing bucket's share of a proposed top-up. A ratio, so not obfuscated.</summary>
public sealed record StabilityRecoveryDrawDto(string Bucket, decimal Share);

/// <summary>One carried drawdown, as the optimistic client replay needs to seed its queue.</summary>
public sealed record StabilityReloadObligationDto(
    string TransactionId,
    string OriginalAmount,
    string RemainingAmount,
    string? Date,
    int? RepaymentCycles);

/// <summary>
/// One marked withdrawal on the IOU, oldest first. <c>RemainingAtStart</c> lets the client rebuild
/// the whole plan (payment, estimate and schedule) with <c>lib/stabilityIou.ts</c> from this list.
/// </summary>
public sealed record StabilityIouWithdrawalDto(
    string TransactionId,
    string Date,
    string Description,
    string OriginCycleKey,
    string OriginalAmount,
    string RemainingAtStart,
    string RemainingAmount,
    int RepaymentCycles,
    string Share);

/// <summary>
/// The emergency-fund IOU the dashboard carries. Money fields are obfuscated strings, matching every
/// other money field in the dashboard payload.
/// <para>
/// <c>SuggestedDraws</c> carries shares rather than amounts on purpose: the amount depends on an
/// income figure the server does not know at dashboard time. The client turns the shares into
/// amounts as the user types, and the server recomputes them authoritatively on save.
/// </para>
/// </summary>
public sealed record StabilityRecoveryDto(
    bool IsActive,
    string MarkedTotal,
    string Target,
    string CurrentBalance,
    string OutstandingShortfall,
    string OpeningOutstanding,
    string? OpeningOldestDate,
    IReadOnlyList<StabilityReloadObligationDto> OpeningObligations,
    string CycleKey,
    // The fixed payment this cycle, what has gone back so far (salary share included) and what is
    // still due. A missed payment is never carried into the next one.
    string PaymentThisCycle,
    string PutBackThisCycle,
    string DueThisCycle,
    string PaymentNextCycle,
    // Owed money exists but every withdrawal left this cycle, so the first payment is next cycle.
    bool IsDeferred,
    // clear | deferred | covered | due (StabilityIouStatus).
    string Status,
    // Cycles left and the cycle the IOU clears in if exactly the payment goes back each cycle.
    int EstimatedCyclesLeft,
    string? EstimatedClearCycleKey,
    IReadOnlyList<StabilityIouWithdrawalDto> Withdrawals,
    string RepaidTotal,
    string EssentialsCommitted,
    string RewardsCommitted,
    // Growth's unpaid bills plus what its commitments hold or still need this cycle: a top-up drawn
    // from Growth must not spend it.
    string GrowthCommitted,
    IReadOnlyList<StabilityRecoveryDrawDto> SuggestedDraws,
    // The exact date of the oldest still-outstanding marked drawdown, or null when nothing is owed.
    // A ledger date filter is its only use.
    string? RecoveryFromDate,
    // The Stability targets the cycle's replay used, oldest first: the one in force at its start
    // plus each revision saved during it. The client's optimistic replay needs the same timeline.
    IReadOnlyList<StabilityPlanPointDto> PlanPoints,
    // What the fund reaching its target dropped from the IOU during this cycle, so the app can say
    // it ended because the fund is full. Zero when nothing was owed at attainment.
    string ClearedAtTargetThisCycle,
    // The net balance corrections the cycle opened with; see ReloadState.Corrections.
    string OpeningCorrections);

/// <summary>One Stability target and when it took effect (ISO-8601 UTC).</summary>
public sealed record StabilityPlanPointDto(string EffectiveAt, string Target);

/// <summary>The fund's live position, used by the income path to hold a split to the target.</summary>
public sealed record StabilityState(
    decimal CurrentBalance,
    decimal Target,
    decimal OutstandingObligation,
    int Year,
    int MonthIndex,
    // What the figures above were replayed from, for asking what one more movement would change.
    ReloadPosition Position);

/// <summary>The IOU in one cycle, in plain decimals for server-side readers.</summary>
public sealed record StabilityRecoverySchedule(
    string CycleKey,
    decimal CurrentBalance,
    decimal Target,
    decimal Outstanding,
    IReadOnlyList<StabilityIouEntry> Entries,
    StabilityIouPlan Plan,
    decimal ClearedAtTargetThisCycle = 0m);


/// <summary>
/// Loads the state <see cref="StabilityIouPlanner"/> needs and packages its output for the
/// dashboard. The EF half of the feature; every decision worth testing lives in the planner.
/// </summary>
public partial class StabilityRecoveryService
{
    private const string Stability = "Stability";

    private readonly AppDbContext _context;
    private readonly CycleBalanceService _cycleBalanceService;
    private readonly FinancialClock _financialClock;
    private readonly StabilityPlanRevisionService _planRevisionService;
    private readonly ILogger<StabilityRecoveryService>? _logger;

    public StabilityRecoveryService(
        AppDbContext context,
        CycleBalanceService cycleBalanceService,
        FinancialClock? financialClock = null,
        StabilityPlanRevisionService? planRevisionService = null,
        ILogger<StabilityRecoveryService>? logger = null)
    {
        _context = context;
        _cycleBalanceService = cycleBalanceService;
        _financialClock = financialClock ?? FinancialClock.Utc;
        _planRevisionService = planRevisionService ?? new StabilityPlanRevisionService(context);
        _logger = logger;
    }

    // `rebuildIncompleteDetail: false` reads the snapshot as it is: the income path needs only the
    // outstanding total, which an anonymous aggregate still carries correctly.
    private async Task<ReloadState> LoadOpeningReloadAsync(
        int year,
        int monthIndex,
        int cycleDay,
        CancellationToken cancellationToken,
        bool rebuildIncompleteDetail = true)
    {
        async Task<(decimal Outstanding, DateOnly? OldestDate, string? Obligations)?> LoadPreviousAsync()
        {
            return await _context.CycleBalances
                .AsNoTracking()
                .Where(balance => balance.Year < year || (balance.Year == year && balance.MonthIndex < monthIndex))
                .OrderByDescending(balance => balance.Year)
                .ThenByDescending(balance => balance.MonthIndex)
                .Select(balance => new ValueTuple<decimal, DateOnly?, string?>(
                    balance.StabilityReloadOutstanding,
                    balance.StabilityReloadOldestDate,
                    balance.StabilityReloadObligations))
                .FirstOrDefaultAsync(cancellationToken);
        }

        static ReloadState ToOpening((decimal Outstanding, DateOnly? OldestDate, string? Obligations)? row) =>
            row is null
                ? new ReloadState(0m, null, 0m, 0m)
                : StabilityReloadObligationCache.OpeningState(
                    row.Value.Outstanding,
                    row.Value.OldestDate,
                    row.Value.Obligations);

        static bool HasCompleteObligationDetail(ReloadState opening) =>
            opening.Outstanding <= 0m
            || opening.Obligations is { Count: > 0 }
                && opening.Obligations.All(obligation => obligation.Date.HasValue)
                && opening.Obligations.Sum(obligation => obligation.RemainingAmount) == opening.Outstanding;

        var opening = ToOpening(await LoadPreviousAsync());
        if (!rebuildIncompleteDetail || HasCompleteObligationDetail(opening)) return opening;

        // An anonymous aggregate can preserve the amount but cannot assign independent deadlines.
        // CycleBalance is derived, so rebuild it from the authoritative transaction history once
        // instead of silently giving old money a new three-cycle window.
        _logger?.LogWarning(
            "Rebuilding derived cycle balances because Stability IOU obligation detail is incomplete");
        await _cycleBalanceService.InvalidateAllAsync(cancellationToken);
        await _cycleBalanceService.EnsureComputedThroughAsync(
            year, monthIndex, cycleDay, cancellationToken);
        opening = ToOpening(await LoadPreviousAsync());
        if (!HasCompleteObligationDetail(opening))
        {
            throw new InvalidOperationException(
                "Stability IOU obligation detail could not be rebuilt from transaction history.");
        }
        return opening;
    }

    /// <summary>
    /// Builds the dashboard's IOU block for the cycle the caller is showing.
    /// <para>
    /// <c>essentialsCommitted</c> is this cycle's unpaid Essentials bills, which the caller already
    /// has. The caller also supplies unpaid recurring Rewards and Growth bills. Each active commitment is then
    /// added to the floor of the bucket it draws on (Essentials, Growth or Rewards), so refilling the
    /// buffer never spends money already promised somewhere else.
    /// </para>
    /// </summary>
    public async Task<StabilityRecoveryDto> BuildAsync(
        FinancialSetting setting,
        int year,
        int monthIndex,
        IReadOnlyList<Transaction> activeCycleTxs,
        decimal openingStability,
        decimal currentStability,
        decimal essentialsCommitted,
        CancellationToken cancellationToken = default,
        decimal rewardsRecurringCommitted = 0m,
        decimal growthRecurringCommitted = 0m)
    {
        var planRevisions = await _planRevisionService.GetAsync(setting, cancellationToken);

        // Rebuild the cache before reading the prior reload state. InvalidateFromAsync deletes
        // cached rows on every transaction mutation, so replaying from a partially-invalidated
        // table would silently forget an older obligation.
        await _cycleBalanceService.EnsureComputedThroughAsync(year, monthIndex, setting.CycleDay, cancellationToken);

        // The preceding snapshot carries the open FIFO identities. If a legacy or malformed row
        // lacks that detail, LoadOpeningReloadAsync replaces the derived snapshots from
        // authoritative history before any withdrawal is placed in its cycle.
        var openingReload = await LoadOpeningReloadAsync(
            year, monthIndex, setting.CycleDay, cancellationToken);
        var (cycleStart, cycleEnd, _) = CategoryAttributionService.GetCycleRange(year, monthIndex, setting.CycleDay);
        var cycleEndInclusiveUtc = _financialClock.UtcAtStartOfDay(DateOnly.FromDateTime(cycleEnd).AddDays(1)).AddTicks(-1);
        var planPoints = StabilityPlanRevisionService
            .PointsForCycle(planRevisions, cycleStart, cycleEnd, _financialClock)
            .ToList();
        var replay = StabilityReloadLedger.Replay(
            openingReload,
            openingStability,
            planPoints,
            StabilityReloadLedger.DescribeAll(activeCycleTxs));

        var currentCycleKey = StabilityIouPlanner.CycleKey(year, monthIndex);
        var entries = BuildIouEntries(openingReload, replay, setting.CycleDay);
        var target = StabilityPlanRevisionService.At(planRevisions, cycleEndInclusiveUtc).TargetStabilityFund;
        var plan = StabilityIouPlanner.Compute(
            currentCycleKey,
            replay.RepaidThisRun,
            entries,
            StabilityIouPlanner.RoomToTarget(target, currentStability));
        var descriptions = await LoadDescriptionsAsync(entries, activeCycleTxs, cancellationToken);
        var entryDates = (replay.Obligations ?? [])
            .Where(obligation => obligation.Date.HasValue)
            .ToDictionary(obligation => obligation.TransactionId, obligation => obligation.Date!.Value.ToString("yyyy-MM-dd"), StringComparer.Ordinal);
        var anchorDate = replay.Outstanding > 0m ? replay.OldestOutstandingDate : null;

        var goalCommitments = await GetGoalCommitmentsAsync(year, monthIndex, setting.CycleDay, cancellationToken);
        var committedEssentials = essentialsCommitted
            + goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Essentials);
        var committedRewards = rewardsRecurringCommitted
            + goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Rewards);
        var committedGrowth = growthRecurringCommitted
            + goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Growth);

        return new StabilityRecoveryDto(
            replay.Outstanding > 0m,
            ObfuscationHelper.Obfuscate(replay.OpenMarkedTotal),
            ObfuscationHelper.Obfuscate(target),
            ObfuscationHelper.Obfuscate(currentStability),
            ObfuscationHelper.Obfuscate(replay.Outstanding),
            ObfuscationHelper.Obfuscate(openingReload.Outstanding),
            openingReload.OldestOutstandingDate?.ToString("yyyy-MM-dd"),
            (openingReload.Obligations ?? [])
                .Select(obligation => new StabilityReloadObligationDto(
                    obligation.TransactionId,
                    ObfuscationHelper.Obfuscate(obligation.OriginalAmount),
                    ObfuscationHelper.Obfuscate(obligation.RemainingAmount),
                    obligation.Date?.ToString("yyyy-MM-dd"),
                    obligation.RepaymentCycles))
                .ToList(),
            currentCycleKey,
            ObfuscationHelper.Obfuscate(plan.PaymentThisCycle),
            ObfuscationHelper.Obfuscate(plan.PutBackThisCycle),
            ObfuscationHelper.Obfuscate(plan.DueThisCycle),
            ObfuscationHelper.Obfuscate(plan.PaymentNextCycle),
            plan.IsDeferred,
            plan.Status,
            plan.EstimatedCyclesLeft,
            plan.EstimatedClearCycleKey,
            entries.Zip(plan.Entries)
                .Select(pair => new StabilityIouWithdrawalDto(
                    pair.First.Id,
                    entryDates.GetValueOrDefault(pair.First.Id, string.Empty),
                    descriptions.GetValueOrDefault(pair.First.Id, string.Empty),
                    pair.First.OriginCycleKey,
                    ObfuscationHelper.Obfuscate(pair.Second.OriginalAmount),
                    ObfuscationHelper.Obfuscate(pair.First.RemainingAtStart),
                    ObfuscationHelper.Obfuscate(pair.Second.Remaining),
                    pair.Second.RepaymentCycles,
                    ObfuscationHelper.Obfuscate(pair.Second.Share)))
                .ToList(),
            ObfuscationHelper.Obfuscate(replay.OpenRepaidTotal),
            ObfuscationHelper.Obfuscate(committedEssentials),
            ObfuscationHelper.Obfuscate(committedRewards),
            ObfuscationHelper.Obfuscate(committedGrowth),
            BuildSuggestedDraws(setting),
            anchorDate?.ToString("yyyy-MM-dd"),
            planPoints
                .Select(point => new StabilityPlanPointDto(
                    DateTime.SpecifyKind(point.EffectiveAt, DateTimeKind.Utc)
                        .ToString("yyyy-MM-ddTHH:mm:ss.fffZ",System.Globalization.CultureInfo.InvariantCulture),
                    ObfuscationHelper.Obfuscate(point.TargetStabilityFund)))
                .ToList(),
            ObfuscationHelper.Obfuscate(replay.ClearedAtTarget),
            ObfuscationHelper.Obfuscate(openingReload.Corrections));
    }

    // Descriptions for the withdrawal list. Older withdrawals are outside this cycle's rows, so the
    // few still on the IOU are looked up by id (tenancy filters apply).
    private async Task<IReadOnlyDictionary<string, string>> LoadDescriptionsAsync(
        IReadOnlyList<StabilityIouEntry> entries,
        IReadOnlyList<Transaction> cycleTxs,
        CancellationToken cancellationToken)
    {
        var result = cycleTxs
            .Where(transaction => entries.Any(entry => entry.Id == transaction.Id))
            .ToDictionary(transaction => transaction.Id, transaction => transaction.Description, StringComparer.Ordinal);
        var missing = entries.Select(entry => entry.Id).Where(id => !result.ContainsKey(id)).ToList();
        if (missing.Count == 0) return result;
        var older = await _context.Transactions
            .AsNoTracking()
            .Where(transaction => missing.Contains(transaction.Id))
            .Select(transaction => new { transaction.Id, transaction.Description })
            .ToListAsync(cancellationToken);
        foreach (var item in older) result[item.Id] = item.Description;
        return result;
    }
}
