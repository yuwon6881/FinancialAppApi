using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class FinancialService
{
    /// <summary>
    /// What the cycle recap compares a cycle against: one earlier cycle's money in and out, its
    /// spending by category and how far each bucket moved. Every field has the name, shape and rules
    /// it has on the dashboard, but nothing else is worked out: no opening balances, accounts, bills,
    /// guides or plan, none of which the comparison reads. Never changes the selected cycle.
    /// </summary>
    public async Task<object> GetCycleComparisonAsync(
        string? queryMonth = null,
        int? queryYear = null,
        CancellationToken cancellationToken = default)
    {
        var cycle = await ResolveCycleContextAsync(queryMonth, queryYear, persist: false, cancellationToken);
        var range = CategoryAttributionService.GetCycleRange(cycle.ActiveYear, cycle.ActiveMonthIndex, cycle.CycleDay);
        var start = TransactionDate.StartOfDate(DateOnly.FromDateTime(range.start));
        var endExclusive = TransactionDate.ExclusiveEndOfDate(DateOnly.FromDateTime(range.end));
        var rows = (await _context.Transactions
                .AsNoTracking()
                .Where(transaction => transaction.Date >= start && transaction.Date < endExclusive)
                .Select(transaction => new { transaction.Date, transaction.Amount, transaction.Category, transaction.LedgerCategory })
                .ToListAsync(cancellationToken))
            .Select(row => new Transaction
            {
                Date = row.Date,
                Amount = row.Amount,
                Category = row.Category,
                LedgerCategory = row.LedgerCategory,
            })
            .ToList();

        decimal Total(Func<Transaction, bool> counts) => Math.Abs(rows.Where(counts).Sum(row => row.Amount));

        return new
        {
            cycleLabel = range.label,
            categories = new[] { "Essentials", "Growth", "Stability", "Rewards" }
                .Select(bucket => new
                {
                    name = bucket,
                    incomeAllocated = ObfuscationHelper.Obfuscate(ReportMetricsCalculator.IncomeAllocatedTo(rows, bucket)),
                    netChange = ObfuscationHelper.Obfuscate(rows.Sum(row => CategoryAttributionService.GetCategoryAmount(row, bucket))),
                    spent = ObfuscationHelper.Obfuscate(Total(row =>
                        TransactionReportSemantics.IsReportableOutflow(row)
                        && string.Equals(row.LedgerCategory, bucket, StringComparison.OrdinalIgnoreCase))),
                })
                .ToList(),
            stats = new
            {
                monthlyIncome = ObfuscationHelper.Obfuscate(Total(TransactionReportSemantics.IsReportableIncome)),
                monthlyInflow = ObfuscationHelper.Obfuscate(Total(TransactionReportSemantics.IsReportableInflow)),
                monthlyExpenses = ObfuscationHelper.Obfuscate(Total(TransactionReportSemantics.IsReportableOutflow)),
            },
            monthlyCategoryBreakdown = ObfuscateBreakdown(ReportMetricsCalculator.BuildBreakdown(rows)),
        };
    }
}
