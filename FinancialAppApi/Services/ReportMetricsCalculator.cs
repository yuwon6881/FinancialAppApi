using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services;

public sealed record ReportBreakdownItem(string Category, decimal Amount);

public sealed record ReportSummaryInsights(
    string? LargestExpenseDescription,
    decimal? LargestExpenseAmount,
    string? BiggestDayDate,
    decimal? BiggestDayTotal,
    decimal? AverageDailySpend,
    int CycleLengthDays,
    decimal? VelocityFirstHalf,
    decimal? VelocitySecondHalf,
    int NoSpendDays,
    int ExpenseEntryCount,
    decimal CommittedSpend,
    decimal DiscretionarySpend,
    int ElapsedDays,
    // The row behind the two largest-expense figures, for a caller that links to it.
    Transaction? LargestExpense = null);

/// <summary>
/// The figures a cycle's reports and recap are built from. Insights, the cycle summary and Ask AI all
/// read them from here, and the app's own copy is held to them by the <c>cycle-report</c> parity
/// fixture, so the same cycle can never be described two ways:
/// <list type="bullet">
/// <item>A cycle with an odd number of days gives its first half the extra day.</item>
/// <item>The daily average is what was spent so far over the days so far. Nothing spent is an average
/// of zero; only a cycle that has not started has none.</item>
/// <item>Of two equal expenses, or two equal days, the more recent one is named.</item>
/// </list>
/// </summary>
public static class ReportMetricsCalculator
{
    public static List<ReportBreakdownItem> BuildBreakdown(IEnumerable<Transaction> transactions) =>
        transactions
            .Where(TransactionReportSemantics.IsReportableOutflow)
            .GroupBy(
                transaction => string.IsNullOrWhiteSpace(transaction.Category) ? "Other" : transaction.Category.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new ReportBreakdownItem(group.Key, Math.Abs(group.Sum(item => item.Amount))))
            .OrderByDescending(item => item.Amount)
            .ThenBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static ReportSummaryInsights BuildSummaryInsights(
        IEnumerable<Transaction> transactions,
        DateTime start,
        DateTime endExclusive,
        DateOnly? asOfDate = null)
    {
        var expenses = transactions.Where(TransactionReportSemantics.IsReportableOutflow).ToList();
        var largest = expenses
            .OrderBy(transaction => transaction.Amount)
            .ThenByDescending(transaction => TransactionDate.ToDateOnly(transaction.Date))
            .ThenBy(transaction => transaction.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        var biggestDay = expenses
            .GroupBy(transaction => TransactionDate.ToDateOnly(transaction.Date))
            .Select(group => new { Date = group.Key, Total = Math.Abs(group.Sum(item => item.Amount)) })
            .OrderByDescending(day => day.Total)
            .ThenByDescending(day => day.Date)
            .FirstOrDefault();

        var startDate = DateOnly.FromDateTime(start);
        var endDate = DateOnly.FromDateTime(endExclusive);
        var cycleLengthDays = Math.Max(0, endDate.DayNumber - startDate.DayNumber);
        var firstHalfDays = (cycleLengthDays + 1) / 2;
        var secondHalfStart = startDate.AddDays(firstHalfDays);
        var totalSpend = Math.Abs(expenses.Sum(transaction => transaction.Amount));
        var firstHalf = expenses
            .Where(transaction => TransactionDate.ToDateOnly(transaction.Date) < secondHalfStart)
            .Sum(transaction => Math.Abs(transaction.Amount));
        var secondHalf = totalSpend - firstHalf;

        var today = asOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var elapsedDays = today < startDate
            ? 0
            : today >= endDate
                ? cycleLengthDays
                : today.DayNumber - startDate.DayNumber + 1;

        var maxObservedDate = today < endDate.AddDays(-1) ? today : endDate.AddDays(-1);
        var elapsedExpenses = expenses
            .Where(transaction => TransactionDate.ToDateOnly(transaction.Date) >= startDate &&
                TransactionDate.ToDateOnly(transaction.Date) <= maxObservedDate)
            .ToList();
        var distinctExpenseDays = elapsedExpenses
            .Select(transaction => TransactionDate.ToDateOnly(transaction.Date))
            .Distinct()
            .Count();

        return new ReportSummaryInsights(
            largest?.Description,
            largest is null ? null : Math.Abs(largest.Amount),
            biggestDay?.Date.ToString("yyyy-MM-dd"),
            biggestDay?.Total,
            // Future-dated ledger entries belong to the cycle totals but do not affect elapsed pacing.
            elapsedDays > 0 ? Math.Abs(elapsedExpenses.Sum(transaction => transaction.Amount)) / elapsedDays : null,
            cycleLengthDays,
            expenses.Count > 0 ? firstHalf : null,
            expenses.Count > 0 ? secondHalf : null,
            Math.Max(0, elapsedDays - distinctExpenseDays),
            expenses.Count,
            Math.Abs(expenses.Where(transaction => !string.IsNullOrEmpty(transaction.RecurringPaymentId)).Sum(transaction => transaction.Amount)),
            Math.Abs(expenses.Where(transaction => string.IsNullOrEmpty(transaction.RecurringPaymentId)).Sum(transaction => transaction.Amount)),
            elapsedDays,
            largest);
    }

    public static decimal IncomeAllocatedTo(IEnumerable<Transaction> transactions, string bucket) =>
        transactions
            .Where(transaction =>
                transaction.Amount > 0m &&
                (transaction.LedgerCategory.StartsWith("IncomeSplit:", StringComparison.OrdinalIgnoreCase) ||
                 transaction.LedgerCategory.StartsWith("Transfer:Income->", StringComparison.OrdinalIgnoreCase)))
            .Sum(transaction => CategoryAttributionService.GetCategoryAmount(transaction, bucket));
}
