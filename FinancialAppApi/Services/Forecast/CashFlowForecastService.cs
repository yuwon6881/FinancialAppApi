using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Loans;
using FinancialAppApi.Services.SavingsGoals;
using FinancialAppApi.Services.Stability;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Forecast;

/// <summary>A temporary what-if line. Bucket null means income that is split like a salary.</summary>
public sealed record CashFlowScenarioItem(DateOnly Date, decimal Amount, string? Bucket, string Label);

/// <summary>
/// Everything the user can change in the forecast workspace. Nothing here is stored: the scenario
/// is evaluated against the user's real balances, settings and bills and then discarded.
/// </summary>
public sealed record CashFlowScenario(
    int Cycles,
    decimal? IncomePerCycle,
    decimal? EverydaySpendingPerCycle,
    IReadOnlyList<CashFlowScenarioItem> Items,
    IReadOnlyCollection<string> SkippedBills);

public sealed record CashFlowForecastResponse(
    DateOnly Today,
    decimal StabilityTarget,
    CashFlowForecastResult Forecast,
    // Bills the scenario leaves out, so the workspace can name them and offer to bring them back.
    IReadOnlyList<ForecastItem> SkippedBills,
    // Income already recorded this cycle. The projection adds none, so zero means today's balances
    // are still waiting for this cycle's pay.
    decimal IncomeThisCycle);

/// <summary>
/// Gathers the real inputs (bucket balances, allocation settings, upcoming bills) and hands them
/// with the scenario to <see cref="CashFlowForecastCalculator"/>. Read-only over the user's records;
/// like the dashboard, it may fill the derived cycle cache.
/// </summary>
public sealed class CashFlowForecastService(
    AppDbContext context,
    LedgerAccountService accounts,
    RecurringOccurrenceService occurrences,
    FinancialClock clock,
    LoanService? loanService = null,
    StabilityRecoveryService? stabilityService = null)
{
    public const int MinCycles = 1;
    public const int MaxCycles = 12;
    public const int MaxItems = 50;
    public const int MaxSkippedBills = 200;
    public const decimal MaxAmount = 100_000_000m;

    private readonly LoanService _loans = loanService ?? new LoanService(context, clock: clock);
    private readonly StabilityRecoveryService _stability =
        stabilityService ?? new StabilityRecoveryService(context, new CycleBalanceService(context), clock);

    public static string BillKey(string paymentId, DateOnly date) => $"{paymentId}:{date:yyyy-MM-dd}";

    /// <summary>
    /// The balance an interest-only loan still owes after its last instalment. The suffix keeps it
    /// apart from that instalment while the text before the last colon is still the bill's id.
    /// </summary>
    public static string FinalBalanceKey(string paymentId, DateOnly date) => $"{BillKey(paymentId, date)}~final";

    /// <summary>Returns an error message when the scenario is out of range, otherwise null.</summary>
    public static string? Validate(CashFlowScenario scenario)
    {
        if (scenario.Cycles is < MinCycles or > MaxCycles)
            return $"Choose between {MinCycles} and {MaxCycles} cycles.";
        var amountError = AmountError("Income", scenario.IncomePerCycle)
            ?? AmountError("Everyday spending", scenario.EverydaySpendingPerCycle);
        if (amountError is not null) return amountError;
        if (scenario.Items.Count > MaxItems)
            return $"Add at most {MaxItems} what-if items.";
        if (scenario.SkippedBills.Count > MaxSkippedBills)
            return "Too many skipped bills.";
        foreach (var item in scenario.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Label) || item.Label.Trim().Length > 80)
                return "Each what-if item needs a name of up to 80 characters.";
            if (item.Amount == 0m)
                return "Each what-if item needs a non-zero amount.";
            if (Math.Abs(item.Amount) > MaxAmount)
                return "Each what-if item must be 100,000,000 or less.";
            if (item.Bucket is null && item.Amount < 0m)
                return "Extra income must be a positive amount.";
            if (item.Bucket is not null && ForecastBuckets.Normalize(item.Bucket) is null)
                return "Choose Essentials, Growth, Stability or Rewards.";
        }
        return null;
    }

    private static string? AmountError(string name, decimal? amount) => amount switch
    {
        < 0m => $"{name} must be zero or more.",
        > MaxAmount => $"{name} must be 100,000,000 or less.",
        _ => null,
    };

    public async Task<CashFlowForecastResponse> ForecastAsync(CashFlowScenario scenario, CancellationToken ct)
    {
        var today = clock.Today;
        var setting = await context.FinancialSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new FinancialSetting();
        var periods = BuildPeriods(today, setting.CycleDay, scenario.Cycles);
        var horizonEnd = periods[^1].End;

        var ledgerAccounts = await accounts.GetAccountsAsync(ct);
        var balances = ledgerAccounts.Count == 0
            ? new Dictionary<string, decimal>()
            : await accounts.GetBalancesAsync(ledgerAccounts, ct);
        var opening = ForecastBuckets.All.ToDictionary(
            bucket => bucket,
            bucket => ledgerAccounts
                .Where(account => string.Equals(account.Bucket, bucket, StringComparison.OrdinalIgnoreCase))
                .Sum(account => balances.GetValueOrDefault(account.Id)));

        var bills = await LoadBillsAsync(ledgerAccounts, today, horizonEnd, setting.CycleDay, ct);
        var skipped = scenario.SkippedBills.ToHashSet(StringComparer.Ordinal);
        var skippedBills = bills.Where(bill => bill.SourceId is not null && skipped.Contains(bill.SourceId)).ToList();
        var items = bills
            .Except(skippedBills)
            .Concat(scenario.Items.Select(item => new ForecastItem(
                item.Date, item.Amount, ForecastBuckets.Normalize(item.Bucket), item.Label.Trim(), ForecastItemKinds.Scenario)))
            .ToList();

        var result = CashFlowForecastCalculator.Project(new CashFlowForecastInput(
            periods,
            opening,
            new ForecastAllocations(setting.EssentialsAlloc, setting.GrowthAlloc, setting.StabilityAlloc, setting.RewardsAlloc),
            setting.TargetStabilityFund,
            setting.StabilityOverflowRedirect,
            scenario.IncomePerCycle,
            scenario.EverydaySpendingPerCycle,
            items)
        {
            Commitments = await LoadCommitmentsAsync(today, setting.CycleDay, ct),
            StabilityOwed = (await _stability.GetStabilityStateAsync(setting, today, null, ct)).OutstandingObligation,
        });
        return new CashFlowForecastResponse(
            today, setting.TargetStabilityFund, result, skippedBills, await IncomeThisCycleAsync(today, setting.CycleDay, ct));
    }

    /// <summary>Open commitments at the pace their own page shows, so the two never disagree.</summary>
    private async Task<List<ForecastCommitment>> LoadCommitmentsAsync(DateOnly today, int cycleDay, CancellationToken ct)
    {
        var goals = await context.SavingsGoals.AsNoTracking()
            .Where(goal => goal.Status == SavingsGoalStatus.Active)
            .ToListAsync(ct);
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        var cycleKey = StabilityIouPlanner.CycleKey(year, monthIndex);
        var commitments = new List<ForecastCommitment>(goals.Count);
        foreach (var goal in goals)
        {
            if (ForecastBuckets.Normalize(goal.FundingBucket) is not { } bucket) continue;
            var pace = SavingsGoalPacing.ComputePace(goal, today, cycleDay, cycleKey);
            commitments.Add(new ForecastCommitment(
                bucket, goal.EarmarkedAmount, pace.OutstandingThisCycle, pace.Remaining, pace.CyclesRemaining));
        }
        return commitments;
    }

    private async Task<decimal> IncomeThisCycleAsync(DateOnly today, int cycleDay, CancellationToken ct)
    {
        var range = AI.AiCycleResolver.Range(AI.AiCycleResolver.Current(today, cycleDay), cycleDay);
        var start = TransactionDate.StartOfDate(range.FirstDate);
        var end = TransactionDate.ExclusiveEndOfDate(range.LastDate);
        var inflows = await context.Transactions.AsNoTracking()
            .Where(transaction => transaction.Date >= start && transaction.Date < end && transaction.Amount > 0m)
            .Select(transaction => new { transaction.Amount, transaction.Category, transaction.LedgerCategory })
            .ToListAsync(ct);
        return inflows
            .Where(row => TransactionReportSemantics.IsReportableIncome(row.Amount, row.Category, row.LedgerCategory))
            .Sum(row => row.Amount);
    }

    /// <summary>The rest of the current cycle (from today) followed by <paramref name="cycles"/> whole cycles.</summary>
    public static IReadOnlyList<ForecastPeriod> BuildPeriods(DateOnly today, int cycleDay, int cycles)
    {
        var current = AI.AiCycleResolver.Current(today, cycleDay);
        var currentRange = AI.AiCycleResolver.Range(current, cycleDay);
        var periods = new List<ForecastPeriod>
        {
            new(today, currentRange.LastDate, "Rest of this cycle", true)
        };
        for (var offset = 1; offset <= cycles; offset++)
        {
            var cycle = current.AddCycles(offset);
            var range = AI.AiCycleResolver.Range(cycle, cycleDay);
            periods.Add(new ForecastPeriod(range.FirstDate, range.LastDate, AI.AiCycleResolver.Label(cycle, cycleDay), false));
        }
        return periods;
    }

    /// <summary>
    /// Every bill still to be paid between today and the horizon. Tracked occurrences supply what
    /// is still owed (a partial owes only its remainder; a resolved one owes nothing, and an
    /// overdue unresolved occurrence remains due across cycle boundaries). Untracked future dates come from the
    /// schedule at the bill's current amount, except that a loan's own schedule decides its last
    /// instalment, when it is repaid, and the balance an interest-only loan owes at the end of its
    /// term. Paused bills are left out, as in committed totals.
    /// </summary>
    private async Task<List<ForecastItem>> LoadBillsAsync(
        IReadOnlyList<LedgerAccount> ledgerAccounts,
        DateOnly today,
        DateOnly horizonEnd,
        int cycleDay,
        CancellationToken ct)
    {
        var payments = await context.RecurringPayments.AsNoTracking().Where(payment => payment.Active).ToListAsync(ct);
        if (payments.Count == 0) return [];

        var activeIds = payments.Select(payment => payment.Id).ToArray();
        var trackedQuery = context.RecurringPaymentOccurrences.AsNoTracking()
            .Where(occurrence => activeIds.Contains(occurrence.RecurringPaymentId)
                && occurrence.OccurrenceDate <= horizonEnd);
        // Older resolved rows can't affect the projection. Query overdue rows by unresolved status.
        var tracked = await trackedQuery.Where(occurrence => occurrence.OccurrenceDate >= today
            || occurrence.Status == RecurringOccurrenceStatus.Pending
            || occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid).ToListAsync(ct);
        var paidRows = !tracked.Any(occurrence => occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid)
            ? []
            : await (
                from occurrence in trackedQuery
                where occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid
                join transaction in context.Transactions.AsNoTracking()
                    on new { PaymentId = occurrence.RecurringPaymentId, Date = (DateOnly?)occurrence.OccurrenceDate }
                    equals new { PaymentId = transaction.RecurringPaymentId, Date = transaction.RecurringOccurrenceDate }
                select transaction).ToListAsync(ct);
        var paidByOccurrence = RecurringOccurrenceAmounts.PaidByOccurrence(paidRows);

        var bucketByAccount = ledgerAccounts.ToDictionary(account => account.Id, account => account.Bucket, StringComparer.Ordinal);
        var trackedByKey = tracked
            .GroupBy(occurrence => (occurrence.RecurringPaymentId, occurrence.OccurrenceDate))
            .ToDictionary(group => group.Key, group => group.First());
        var trackedDates = tracked.ToLookup(occurrence => occurrence.RecurringPaymentId, occurrence => occurrence.OccurrenceDate);
        var loans = await _loans.GetLoansForBillsAsync(activeIds, ct);

        var items = new List<ForecastItem>();
        foreach (var payment in payments)
        {
            string? BucketOf(string? accountId) =>
                accountId is not null && bucketByAccount.TryGetValue(accountId, out var accountBucket)
                    ? ForecastBuckets.Normalize(accountBucket)
                    : ForecastBuckets.Normalize(payment.LedgerCategory);

            var loan = loans.TryGetValue(payment.Id, out var loanView) ? LoanBillSchedule.From(loanView) : null;
            var dates = occurrences
                .GetOccurrencesInRange(payment, today.ToDateTime(TimeOnly.MinValue), horizonEnd.ToDateTime(TimeOnly.MinValue), cycleDay)
                .Select(DateOnly.FromDateTime)
                // A moved bill's new day only counts from the start of tracking: before it, the dates
                // already recorded answer for their months.
                .Where(date => date >= payment.OccurrenceTrackingStartDate)
                .Concat(trackedDates[payment.Id])
                .Distinct()
                .OrderBy(date => date);
            foreach (var date in dates)
            {
                decimal owed;
                string? accountId = payment.AccountId;
                if (trackedByKey.TryGetValue((payment.Id, date), out var occurrence))
                {
                    owed = RecurringOccurrenceAmounts.Outstanding(occurrence, payment.Amount, paidByOccurrence);
                    accountId = RecurringOccurrenceAccounts.Scheduled(occurrence.AccountId, payment.AccountId);
                }
                else
                {
                    owed = loan?.Owed(date, Math.Abs(payment.Amount)) ?? Math.Abs(payment.Amount);
                }
                if (owed <= 0m) continue;

                var bucket = BucketOf(accountId);
                if (bucket is null) continue;

                // An overdue bill is still owed now, so it lands on the first forecast day.
                items.Add(new ForecastItem(
                    date < today ? today : date,
                    -owed,
                    bucket,
                    payment.Name,
                    ForecastItemKinds.Bill,
                    BillKey(payment.Id, date)));
            }

            if (loan?.FinalBalance() is { } final && final.Date <= horizonEnd && BucketOf(payment.AccountId) is { } finalBucket)
            {
                items.Add(new ForecastItem(
                    final.Date < today ? today : final.Date,
                    -final.Amount,
                    finalBucket,
                    $"{payment.Name} final balance",
                    ForecastItemKinds.Bill,
                    FinalBalanceKey(payment.Id, final.Date)));
            }
        }
        return items;
    }
}
