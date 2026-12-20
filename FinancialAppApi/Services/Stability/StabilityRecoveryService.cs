using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Stability;

/// <summary>One contributing bucket's share of a proposed top-up. A ratio, so not obfuscated.</summary>
public sealed record StabilityRecoveryDrawDto(string Bucket, decimal Share);

/// <summary>
/// One carried drawdown. A zero balance retains the paid schedule's credit for optimistic pacing.
/// </summary>
public sealed record StabilityReloadObligationDto(
    string TransactionId,
    string OriginalAmount,
    string RemainingAmount,
    string? Date,
    int? RepaymentCycles);

/// <summary>
/// The recovery schedule for one origin cycle and repayment term. <c>IsDeferred</c> marks the
/// spending cycle itself, where the plan is already known but has not opened yet, so
/// <c>RequiredThisCycle</c> is zero for a reason the client has to be able to say out loud.
/// </summary>
public sealed record StabilityRecoveryCohortDto(
    string OriginCycleKey,
    string FromDate,
    int TransactionCount,
    string RemainingShortfall,
    int CyclesRemaining,
    string RequiredThisCycle,
    bool IsOverdue,
    bool IsDeferred,
    int? RepaymentCycles);

/// <summary>
/// The emergency-fund recovery state the dashboard carries. Money fields are obfuscated strings,
/// matching every other money field in the dashboard payload.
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
    IReadOnlyList<StabilityRecoveryCohortDto> RecoveryCohorts,
    int CyclesRemaining,
    string RequiredThisCycle,
    string ToppedUpThisCycle,
    string OutstandingThisCycle,
    // The part of RequiredThisCycle that is earlier installments not yet put back, so the client can
    // say why the ask is more than one installment.
    string CarriedThisCycle,
    bool IsOverdue,
    // Every plan that still owes money opens in a later cycle, so nothing is due now. Distinct from
    // being ahead of the plan, which the amounts on their own cannot tell it apart from.
    bool IsDeferred,
    string? LastDrawdownCycleKey,
    string RepaidTotal,
    string EssentialsCommitted,
    string RewardsCommitted,
    // What Growth commitments already hold or still need this cycle: a top-up drawn from Growth
    // must not spend it. Growth has no bills, so this is commitments alone.
    string GrowthCommitted,
    IReadOnlyList<StabilityRecoveryDrawDto> SuggestedDraws,
    // RecoveryFromDate is the exact date of the oldest still-outstanding marked drawdown, or null
    // when the obligation has been cleared.
    //
    // A date rather than an amount because the client's only use for it is a ledger date filter:
    // the shortfall is a difference between two balances, and the transactions that produced it are
    // every Stability-attributed row since the fund was last full. Cycle-boundary granularity is
    // deliberate -- an intra-cycle attainment cannot be expressed as a ledger filter at all, and
    // opening the window early can only include movement the user genuinely made, never exclude
    // movement they did not.
    string? RecoveryFromDate,
    // The Stability targets the cycle's replay used, oldest first: the one in force at its start
    // plus each revision saved during it. The client's optimistic replay needs the same timeline;
    // seeding it with only the cycle-end target let a target raised mid-cycle reopen an obligation
    // the server had already cleared under the old one.
    IReadOnlyList<StabilityPlanPointDto> PlanPoints,
    // What the fund reaching its target dropped from put-back plans during this cycle, so Today can
    // say the plan ended because the fund is full rather than just going quiet. Zero when nothing
    // was owed at attainment or the target was not reached this cycle.
    string ClearedAtTargetThisCycle);

/// <summary>One Stability target and when it took effect (ISO-8601 UTC).</summary>
public sealed record StabilityPlanPointDto(string EffectiveAt, string Target);

/// <summary>The fund's live position, used by the income path to hold a split to the target.</summary>
public sealed record StabilityState(
    decimal CurrentBalance,
    decimal Target,
    decimal OutstandingObligation,
    int Year,
    int MonthIndex);

/// <summary>The recovery plan in one cycle, in plain decimals for server-side readers.</summary>
public sealed record StabilityRecoverySchedule(
    string CycleKey,
    decimal CurrentBalance,
    decimal Target,
    decimal Outstanding,
    IReadOnlyList<RecoveryCohortInput> Cohorts,
    RecoveryCohortPlan Plan);


/// <summary>
/// Loads the state <see cref="StabilityRecoveryPlanner"/> needs and packages its output for the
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

        static bool HasCompleteCohortDetail(ReloadState opening) =>
            opening.Outstanding <= 0m
            || opening.Obligations is { Count: > 0 }
                && opening.Obligations.All(obligation => obligation.Date.HasValue)
                && opening.Obligations.Sum(obligation => obligation.RemainingAmount) == opening.Outstanding;

        var opening = ToOpening(await LoadPreviousAsync());
        if (!rebuildIncompleteDetail || HasCompleteCohortDetail(opening)) return opening;

        // An anonymous aggregate can preserve the amount but cannot assign independent deadlines.
        // CycleBalance is derived, so rebuild it from the authoritative transaction history once
        // instead of silently giving old money a new three-cycle window.
        _logger?.LogWarning(
            "Rebuilding derived cycle balances because Stability recovery cohort detail is incomplete");
        await _cycleBalanceService.InvalidateAllAsync(cancellationToken);
        await _cycleBalanceService.EnsureComputedThroughAsync(
            year, monthIndex, cycleDay, cancellationToken);
        opening = ToOpening(await LoadPreviousAsync());
        if (!HasCompleteCohortDetail(opening))
        {
            throw new InvalidOperationException(
                "Stability recovery cohort detail could not be rebuilt from transaction history.");
        }
        return opening;
    }

    private async Task BackfillCurrentCycleRecoveryIntentAsync(
        FinancialSetting setting,
        int year,
        int monthIndex,
        IReadOnlyList<Transaction> cycleTxs,
        IReadOnlyList<StabilityPlanSnapshot> planRevisions,
        CancellationToken cancellationToken)
    {
        var current = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
            _financialClock.Today, setting.CycleDay);
        if (current != (year, monthIndex)) return;

        var changed = false;
        foreach (var parent in cycleTxs.Where(transaction =>
                     transaction.StabilityRecoveryTopUpAmount == null
                     && transaction.Amount > 0m
                     && IsIncome(transaction)
                     && !transaction.Id.Contains("-split-", StringComparison.Ordinal)))
        {
            var childPrefix = parent.Id + "-split-";
            var stabilityCredit = cycleTxs
                .Where(candidate => candidate.Id.StartsWith(childPrefix, StringComparison.Ordinal))
                .Sum(candidate => Math.Max(0m,
                    CategoryAttributionService.GetCategoryAmount(candidate, Stability)));
            var inferred = Math.Round(
                Math.Max(
                    0m,
                    stabilityCredit - parent.Amount * StabilityPlanRevisionService.At(
                        planRevisions,
                        parent.PostedAt).StabilityAlloc),
                2,
                MidpointRounding.AwayFromZero);
            var stored = await _context.Transactions.FirstOrDefaultAsync(
                transaction => transaction.Id == parent.Id
                    && transaction.StabilityRecoveryTopUpAmount == null,
                cancellationToken);
            if (stored == null) continue;
            stored.StabilityRecoveryTopUpAmount = Math.Max(0m, inferred);
            changed = true;
        }
        if (changed)
        {
            await _context.SaveChangesAsync(cancellationToken);
            // The inferred value changes replay, so a cache built before this compatibility
            // repair must not carry the old obligation into later cycles.
            await _cycleBalanceService.InvalidateFromAsync(year, monthIndex, cancellationToken);
        }
    }

    /// <summary>
    /// Builds the dashboard's recovery block for the cycle the caller is showing.
    /// <para>
    /// <c>essentialsCommitted</c> is this cycle's unpaid Essentials bills, which the caller already
    /// has. The caller also supplies unpaid recurring Rewards bills. Each active commitment is then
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
        decimal rewardsRecurringCommitted = 0m)
    {
        var planRevisions = await _planRevisionService.GetAsync(setting, cancellationToken);
        await BackfillCurrentCycleRecoveryIntentAsync(
            setting, year, monthIndex, activeCycleTxs, planRevisions, cancellationToken);

        // Rebuild the cache before reading the prior reload state. InvalidateFromAsync deletes
        // cached rows on every transaction mutation, so replaying from a partially-invalidated
        // table would silently forget an older obligation.
        await _cycleBalanceService.EnsureComputedThroughAsync(year, monthIndex, setting.CycleDay, cancellationToken);

        // The preceding snapshot carries the open FIFO identities and unexpired credits. If a
        // legacy or malformed row lacks that detail, LoadOpeningReloadAsync replaces the derived
        // snapshots from authoritative history before any cohort deadline is calculated.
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
            StabilityReloadLedger.DescribeAll(
                activeCycleTxs,
                transaction => StabilityPlanRevisionService.At(
                    planRevisions,
                    transaction.PostedAt).StabilityAlloc));

        // The pace is anchored on the oldest drawdown that still owes money, which FIFO order puts
        // at the head of the queue. Anchoring on the last cycle that recorded any marked amount kept
        // a drawdown that has since been put back in full driving the deadline -- and reporting the
        // recovery as overdue on the strength of money that is already back.
        var anchorDate = replay.Outstanding > 0m ? replay.OldestOutstandingDate : null;
        string? lastDrawdownCycleKey = null;
        if (anchorDate.HasValue)
        {
            var (anchorYear, anchorMonthIndex) = CategoryAttributionService
                .GetCycleYearAndMonthIndexForDate(anchorDate.Value, setting.CycleDay);
            lastDrawdownCycleKey = StabilityRecoveryPlanner.CycleKey(anchorYear, anchorMonthIndex);
        }
        var cohortInputs = BuildCohortInputs(replay, setting.CycleDay);
        var currentCycleKey = StabilityRecoveryPlanner.CycleKey(year, monthIndex);
        var cohortPlan = StabilityRecoveryPlanner.ComputeCohortPlan(
            cohortInputs,
            currentCycleKey,
            FinancialConstants.StabilityRecoveryCycles,
            replay.Outstanding,
            replay.RepaidThisRun);
        var pace = cohortPlan.Aggregate;

        var goalCommitments = await GetGoalCommitmentsAsync(year, monthIndex, setting.CycleDay, cancellationToken);
        var committedEssentials = essentialsCommitted
            + goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Essentials);
        var committedRewards = rewardsRecurringCommitted
            + goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Rewards);
        var committedGrowth = goalCommitments.GetValueOrDefault(SavingsGoalFundingBucket.Growth);

        return new StabilityRecoveryDto(
            replay.Outstanding > 0m,
            ObfuscationHelper.Obfuscate(replay.OpenMarkedTotal),
            ObfuscationHelper.Obfuscate(
                StabilityPlanRevisionService.At(planRevisions, cycleEndInclusiveUtc).TargetStabilityFund),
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
            cohortPlan.Cohorts
                .Select(cohort => new StabilityRecoveryCohortDto(
                    cohort.OriginCycleKey,
                    cohort.FromDate.ToString("yyyy-MM-dd"),
                    cohort.TransactionCount,
                    ObfuscationHelper.Obfuscate(cohort.RemainingShortfall),
                    cohort.CyclesRemaining,
                    ObfuscationHelper.Obfuscate(cohort.RequiredThisCycle),
                    cohort.IsOverdue,
                    cohort.IsDeferred,
                    cohort.RepaymentCycles))
                .ToList(),
            pace.CyclesRemaining,
            ObfuscationHelper.Obfuscate(pace.RequiredThisCycle),
            ObfuscationHelper.Obfuscate(pace.ToppedUpThisCycle),
            ObfuscationHelper.Obfuscate(pace.OutstandingThisCycle),
            ObfuscationHelper.Obfuscate(pace.CarriedThisCycle),
            pace.IsOverdue,
            pace.IsDeferred,
            lastDrawdownCycleKey,
            ObfuscationHelper.Obfuscate(replay.OpenRepaidTotal),
            ObfuscationHelper.Obfuscate(committedEssentials),
            ObfuscationHelper.Obfuscate(committedRewards),
            ObfuscationHelper.Obfuscate(committedGrowth),
            BuildSuggestedDraws(setting),
            // The oldest drawdown that still owes money is exactly the set the totals above cover, so
            // "see every movement since then" lands on the rows those figures came from.
            anchorDate?.ToString("yyyy-MM-dd"),
            planPoints
                .Select(point => new StabilityPlanPointDto(
                    DateTime.SpecifyKind(point.EffectiveAt, DateTimeKind.Utc)
                        .ToString("yyyy-MM-ddTHH:mm:ss.fffZ",System.Globalization.CultureInfo.InvariantCulture),
                    ObfuscationHelper.Obfuscate(point.TargetStabilityFund)))
                .ToList(),
            ObfuscationHelper.Obfuscate(replay.ClearedAtTarget));
    }
}
