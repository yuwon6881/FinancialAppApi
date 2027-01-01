using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.AI;

public sealed record AiNamedAmount(string Name, decimal Amount, int Count);

public sealed record AiLedgerNet(string LedgerCategory, decimal Net);

public sealed record AiDayAmount(string Date, decimal Total);

public sealed record AiLargestExpense(string Id, string Date, string Description, decimal Amount);

public sealed record AiCycleInsights(
    int CycleLengthDays,
    int ElapsedDays,
    int RemainingDays,
    int NoSpendDaysObserved,
    decimal? AverageDailySpend,
    AiDayAmount? BiggestSpendingDay,
    AiLargestExpense? LargestExpense,
    decimal CommittedSpend,
    decimal DiscretionarySpend,
    decimal SpendFirstHalf,
    decimal SpendSecondHalf);

public sealed record AiCycleSummary(
    string Cycle,
    string Label,
    // Completed | InProgress | NotStarted. An in-progress cycle's figures are "so far".
    string Phase,
    string? ObservedThrough,
    bool HasTransactions,
    int TransactionCount,
    decimal Income,
    decimal Inflow,
    decimal OtherInflow,
    decimal Outflow,
    decimal NetChange,
    IReadOnlyList<AiNamedAmount> CategorySpend,
    IReadOnlyList<AiNamedAmount> OtherInflowByCategory,
    IReadOnlyList<AiLedgerNet> LedgerNet,
    AiCycleInsights? Insights);

// Pure cycle arithmetic over one cycle's rows, shared by the summary and comparison tools. It
// follows TransactionReportSemantics for cash flow and CategoryAttributionService for per-bucket
// net, the same rules the Reports and Dashboard screens use, so the assistant never disagrees
// with them.
public static class AiCycleSummaryCalculator
{
    // Money-bearing insight names the global masker does not already know.
    public static readonly IReadOnlySet<string> AmountProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        "committedSpend", "discretionarySpend", "spendFirstHalf", "spendSecondHalf",
        "outflowChange", "incomeChange", "netChangeChange", "share"
    };

    private static readonly string[] Buckets = ["Essentials", "Growth", "Stability", "Rewards"];

    public static AiCycleSummary Build(
        AiCycle cycle,
        int cycleDay,
        DateOnly today,
        IReadOnlyList<AiTransactionRecord> rows,
        bool includeInsights,
        int topCategories = 8)
    {
        var range = AiCycleResolver.Range(cycle, cycleDay);
        var inCycle = rows.Where(row => row.Date >= range.FirstDate && row.Date <= range.LastDate).ToList();
        var reportable = inCycle
            .Where(row => TransactionReportSemantics.IsReportableCashMovement(row.Amount, row.Category, row.LedgerCategory))
            .ToList();
        var expenses = reportable.Where(row => row.Amount < 0).ToList();
        var inflows = reportable.Where(row => row.Amount > 0).ToList();
        var incomeRows = inflows
            .Where(row => TransactionReportSemantics.IsReportableIncome(row.Amount, row.Category, row.LedgerCategory))
            .ToList();

        var income = incomeRows.Sum(row => row.Amount);
        var inflow = inflows.Sum(row => row.Amount);
        var outflow = Math.Abs(expenses.Sum(row => row.Amount));
        var phase = today > range.LastDate ? "Completed" : today < range.FirstDate ? "NotStarted" : "InProgress";

        return new AiCycleSummary(
            cycle.Key,
            AiCycleResolver.Label(cycle, cycleDay),
            phase,
            phase == "NotStarted" ? null : (today < range.LastDate ? today : range.LastDate).ToString("yyyy-MM-dd"),
            inCycle.Count > 0,
            inCycle.Count,
            income,
            inflow,
            inflow - income,
            outflow,
            inflow - outflow,
            Group(expenses, topCategories),
            Group(inflows.Except(incomeRows).ToList(), topCategories),
            // Bucket net is summed over every row, transfers included: a Transfer:Source->Target
            // row is exactly what moves money between buckets.
            Buckets
                .Select(bucket => new AiLedgerNet(bucket, inCycle.Sum(row => CategoryAttributionService.GetCategoryAmount(
                    new Transaction { Amount = row.Amount, LedgerCategory = row.LedgerCategory }, bucket))))
                .ToList(),
            includeInsights ? Insights(range, today, expenses) : null);
    }

    private static List<AiNamedAmount> Group(IReadOnlyList<AiTransactionRecord> rows, int top) =>
        // Grouped as the category breakdown groups it, a blank category included.
        rows.GroupBy(
                row => string.IsNullOrWhiteSpace(row.Category) ? "Other" : row.Category.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new AiNamedAmount(group.Key, Math.Abs(group.Sum(row => row.Amount)), group.Count()))
            .OrderByDescending(entry => entry.Amount)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Take(top)
            .ToList();

    // The same calculator Insights and the cycle summary use, so the assistant cannot name another
    // average, half or largest expense for a cycle the user is looking at.
    private static AiCycleInsights Insights(AiDateRange range, DateOnly today, IReadOnlyList<AiTransactionRecord> expenses)
    {
        var insights = ReportMetricsCalculator.BuildSummaryInsights(
            expenses.Select(row => new Transaction
            {
                Id = row.Id,
                Date = TransactionDate.StartOfDate(row.Date),
                Description = row.Description,
                Category = row.Category,
                LedgerCategory = row.LedgerCategory,
                Amount = row.Amount,
                RecurringPaymentId = row.RecurringPaymentId,
            }),
            TransactionDate.StartOfDate(range.FirstDate),
            TransactionDate.ExclusiveEndOfDate(range.LastDate),
            today);

        return new AiCycleInsights(
            insights.CycleLengthDays,
            insights.ElapsedDays,
            Math.Max(0, insights.CycleLengthDays - insights.ElapsedDays),
            insights.NoSpendDays,
            insights.AverageDailySpend is { } average ? Math.Round(average, 2) : null,
            insights is { BiggestDayDate: { } date, BiggestDayTotal: { } total } ? new AiDayAmount(date, total) : null,
            insights.LargestExpense is { } largest
                ? new AiLargestExpense(
                    largest.Id,
                    TransactionDate.ToDateOnly(largest.Date).ToString("yyyy-MM-dd"),
                    largest.Description,
                    Math.Abs(largest.Amount))
                : null,
            insights.CommittedSpend,
            insights.DiscretionarySpend,
            insights.VelocityFirstHalf ?? 0m,
            insights.VelocitySecondHalf ?? 0m);
    }
}
