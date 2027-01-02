using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Loans;
using FinancialAppApi.Services.SavingsGoals;
using FinancialAppApi.Services.Stability;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Forecast;

/// <summary>
/// A temporary what-if line. Bucket null means income that is split like a salary. One that repeats
/// lands on its own date and then once in every later cycle. Its id, when the caller gives one, comes
/// back on the lines it produces.
/// </summary>
public sealed record CashFlowScenarioItem(
    DateOnly Date,
    decimal Amount,
    string? Bucket,
    string Label,
    bool EveryCycle = false,
    string? Id = null);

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

/// <summary>What the cycle before this one came to, offered as a starting point for the next ones.</summary>
public sealed record CashFlowLastCycle(decimal Income, decimal EverydaySpending);

public sealed record CashFlowForecastResponse(
    DateOnly Today,
    decimal StabilityTarget,
    CashFlowForecastResult Forecast,
    // Bills the scenario leaves out, so the workspace can name them and offer to bring them back.
    IReadOnlyList<ForecastItem> SkippedBills,
    // Income already recorded this cycle. The projection adds none, so zero means today's balances
    // are still waiting for this cycle's pay.
    decimal IncomeThisCycle,
    CashFlowLastCycle LastCycle,
    // The same projection with every what-if and skipped bill put back as it was, so the workspace
    // can show what the changes do. Null when there are none.
    CashFlowForecastResult? WithoutChanges);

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
    public const int MaxItemIdLength = 100;
    public const decimal MaxAmount = 100_000_000m;

    private const string IncomeShareMarker = "-split-";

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
            if (item.Id?.Length > MaxItemIdLength)
                return $"Keep each what-if item's id under {MaxItemIdLength} characters.";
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
            // An entry dated ahead has not happened yet, so it is not in today's balances: it is one
            // of the dated movements below.
            : await accounts.GetBalancesAsync(ledgerAccounts, ct, TransactionDate.ExclusiveEndOfDate(today));
        var opening = ForecastBuckets.All.ToDictionary(
            bucket => bucket,
            bucket => ledgerAccounts
                .Where(account => string.Equals(account.Bucket, bucket, StringComparison.OrdinalIgnoreCase))
                .Sum(account => balances.GetValueOrDefault(account.Id)));

        var bills = await LoadBillsAsync(ledgerAccounts, today, horizonEnd, setting.CycleDay, ct);
        var skipped = scenario.SkippedBills.ToHashSet(StringComparer.Ordinal);
        var skippedBills = bills.Where(bill => bill.SourceId is not null && skipped.Contains(bill.SourceId)).ToList();
        var recorded = await LoadRecordedAheadAsync(ledgerAccounts, today, horizonEnd, ct);

        var unchanged = new CashFlowForecastInput(
            periods,
            opening,
            new ForecastAllocations(setting.EssentialsAlloc, setting.GrowthAlloc, setting.StabilityAlloc, setting.RewardsAlloc),
            setting.TargetStabilityFund,
            setting.StabilityOverflowRedirect,
            scenario.IncomePerCycle,
            scenario.EverydaySpendingPerCycle,
            [.. bills, .. recorded])
        {
            Commitments = await LoadCommitmentsAsync(today, setting.CycleDay, ct),
            StabilityOwed = (await _stability.GetStabilityStateAsync(setting, today, null, ct)).OutstandingObligation,
        };
        var changes = scenario.Items.SelectMany(item => Occurrences(item, periods, setting.CycleDay)).ToList();
        var hasChanges = changes.Count > 0 || skippedBills.Count > 0;
        var result = CashFlowForecastCalculator.Project(
            unchanged with { Items = [.. bills.Except(skippedBills), .. recorded, .. changes] });
        var (incomeThisCycle, lastCycle) = await LoadCycleFiguresAsync(today, setting.CycleDay, ct);
        return new CashFlowForecastResponse(
            today,
            setting.TargetStabilityFund,
            result,
            skippedBills,
            incomeThisCycle,
            lastCycle,
            hasChanges ? CashFlowForecastCalculator.Project(unchanged) : null);
    }

    /// <summary>
    /// The dated lines one what-if stands for inside the forecast. A repeating one keeps its day of
    /// the month, held inside each cycle so it lands exactly once in every one, and carries on from a
    /// first date that has since passed.
    /// </summary>
    private static IEnumerable<ForecastItem> Occurrences(CashFlowScenarioItem item, IReadOnlyList<ForecastPeriod> periods, int cycleDay)
    {
        ForecastItem On(DateOnly date) => new(
            date, item.Amount, ForecastBuckets.Normalize(item.Bucket), item.Label.Trim(), ForecastItemKinds.Scenario, item.Id);

        if (!item.EveryCycle)
        {
            if (item.Date >= periods[0].Start && item.Date <= periods[^1].End) yield return On(item.Date);
            yield break;
        }
        var (firstYear, firstMonth) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(item.Date, cycleDay);
        foreach (var period in periods)
        {
            var (year, month) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(period.End, cycleDay);
            var cyclesLater = (year - firstYear) * 12 + month - firstMonth;
            if (cyclesLater < 0) continue;
            var (start, end, _) = CategoryAttributionService.GetCycleRange(year, month, cycleDay);
            var date = item.Date.AddMonths(cyclesLater);
            if (date < DateOnly.FromDateTime(start)) date = DateOnly.FromDateTime(start);
            if (date > DateOnly.FromDateTime(end)) date = DateOnly.FromDateTime(end);
            if (date >= period.Start) yield return On(date);
        }
    }

    /// <summary>
    /// Entries already in the ledger with a date still to come, each on its own day and in the
    /// bucket of the account it touches, by the same rule that decides balances.
    /// </summary>
    private async Task<List<ForecastItem>> LoadRecordedAheadAsync(
        IReadOnlyList<LedgerAccount> ledgerAccounts, DateOnly today, DateOnly horizonEnd, CancellationToken ct)
    {
        var from = TransactionDate.ExclusiveEndOfDate(today);
        var to = TransactionDate.ExclusiveEndOfDate(horizonEnd);
        var rows = await context.Transactions.AsNoTracking()
            .Where(transaction => transaction.Date >= from && transaction.Date < to)
            .OrderBy(transaction => transaction.Date)
            .ThenBy(transaction => transaction.Id)
            .ToListAsync(ct);
        if (rows.Count == 0) return [];

        var accountsById = ledgerAccounts.ToDictionary(account => account.Id, StringComparer.Ordinal);
        var names = rows.ToDictionary(row => row.Id, row => row.Description, StringComparer.Ordinal);
        var items = new List<ForecastItem>();
        foreach (var row in rows)
        {
            var legs = new Dictionary<string, decimal>(StringComparer.Ordinal);
            LedgerAccountBalanceMath.Accumulate(legs, row, accountsById);
            // A salary is kept as one income row and a share for each bucket. The shares are what
            // moves the balances; they carry the salary's own name.
            var splitAt = row.Id.IndexOf(IncomeShareMarker, StringComparison.Ordinal);
            var sourceId = splitAt < 0 ? row.Id : row.Id[..splitAt];
            var isIncome = splitAt >= 0 || TransactionReportSemantics.IsReportableIncome(row);
            var name = names.GetValueOrDefault(sourceId) is { Length: > 0 } known ? known : row.Description;
            foreach (var bucket in legs
                         .GroupBy(leg => ForecastBuckets.Normalize(accountsById[leg.Key].Bucket))
                         .Where(group => group.Key is not null))
            {
                // A move between two accounts of one bucket leaves that bucket where it was.
                var amount = bucket.Sum(leg => leg.Value);
                if (amount == 0m) continue;
                items.Add(new ForecastItem(
                    TransactionDate.ToDateOnly(row.Date),
                    amount,
                    bucket.Key,
                    string.IsNullOrWhiteSpace(name) ? row.Category : name,
                    ForecastItemKinds.Recorded,
                    Group: isIncome ? $"recorded-{sourceId}" : null));
            }
        }
        return items;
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

    /// <summary>This cycle's recorded income, and what the whole of the last cycle came to.</summary>
    private async Task<(decimal IncomeThisCycle, CashFlowLastCycle LastCycle)> LoadCycleFiguresAsync(
        DateOnly today, int cycleDay, CancellationToken ct)
    {
        var current = AI.AiCycleResolver.Current(today, cycleDay);
        var range = AI.AiCycleResolver.Range(current, cycleDay);
        var thisStart = TransactionDate.StartOfDate(range.FirstDate);
        var start = TransactionDate.StartOfDate(AI.AiCycleResolver.Range(current.AddCycles(-1), cycleDay).FirstDate);
        var end = TransactionDate.ExclusiveEndOfDate(range.LastDate);
        var rows = await context.Transactions.AsNoTracking()
            .Where(transaction => transaction.Date >= start && transaction.Date < end)
            .ToListAsync(ct);
        var byCycle = rows.ToLookup(row => row.Date >= thisStart);
        return (
            byCycle[true].Where(TransactionReportSemantics.IsReportableIncome).Sum(row => row.Amount),
            new CashFlowLastCycle(
                byCycle[false].Where(TransactionReportSemantics.IsReportableIncome).Sum(row => row.Amount),
                -byCycle[false].Where(TransactionReportSemantics.IsEverydayEssentials).Sum(row => row.Amount)));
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
