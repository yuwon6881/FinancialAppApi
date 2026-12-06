using FinancialAppApi.Models;

namespace FinancialAppApi.Services.AI;

public sealed record AiSpendRow(DateOnly Date, string Category, string LedgerCategory, decimal Amount, string? RecurringPaymentId);

public sealed record AiCategoryLimitProgress(
    string Cycle,
    string Category,
    decimal Limit,
    decimal Spent,
    decimal Remaining,
    decimal PendingCommitted,
    decimal ProjectedSpend,
    double PercentUsed,
    // OnTrack | Watch (projected to exceed) | LimitReached (spent exactly the limit) | Exceeded
    string Status,
    bool IsComplete,
    string? ObservedThrough,
    // Low while too little of the cycle has been seen for the pace to be meaningful.
    string Confidence = "Normal");

// Effective-dated category-limit progress. A limit version applies from its cycle onward; the
// projection for an unfinished cycle adds bills still owed (at what they still owe) and the
// non-recurring pace so far, stretched over the whole cycle.
public static class AiCategoryLimitCalculator
{
    public static IReadOnlyList<AiCategoryLimitProgress> Compute(
        IReadOnlyList<CategorySpendingGuide> guideVersions,
        IReadOnlyDictionary<string, string> categoryTypes,
        IReadOnlyList<AiBillStatus> billStatuses,
        IReadOnlyList<AiCycle> cycles,
        int cycleDay,
        DateOnly today,
        IReadOnlyList<AiSpendRow> rows)
    {
        var currentCycleKey = AiCycleResolver.Current(today, cycleDay).Key;
        var results = new List<AiCategoryLimitProgress>();
        foreach (var cycle in cycles)
        {
            var key = cycle.Key;
            var range = AiCycleResolver.Range(cycle, cycleDay);
            var start = range.FirstDate;
            var end = range.LastDate;
            // Same guide and projection rules as the dashboard (CategoryLimitProjection), so Ask AI
            // never contradicts the figure on screen.
            var effectiveGuides = CategoryLimitProjection.EffectiveGuides(guideVersions, categoryTypes, key, currentCycleKey);
            var isComplete = today > end;
            var observedThrough = today < start ? null : (today < end ? today : end).ToString("yyyy-MM-dd");

            // Every bill that still owes something, counted at what it still owes: keyed on
            // "Pending" alone a partly paid bill dropped out, and counted at its full amount it
            // projected the part already spent a second time.
            var pendingByCategory = billStatuses
                .Where(item => RecurringOccurrenceStatus.IsUnresolved(item.Status) &&
                    DateOnly.TryParse(item.DueDate, out var dueDate) && dueDate >= start && dueDate <= end)
                .GroupBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Sum(item => item.Outstanding), StringComparer.OrdinalIgnoreCase);
            var spendByCategory = CategorySpendBuilder.Build(
                rows.Where(row => row.Date >= start && row.Date <= end && row.Amount < 0 &&
                        TransactionReportSemantics.IsReportableCashMovement(row.Amount, row.Category, row.LedgerCategory))
                    .Select(row => new CategorySpendRow(row.Date, row.Category, row.Amount, row.RecurringPaymentId)),
                pendingByCategory,
                today);

            foreach (var guide in effectiveGuides)
            {
                var limit = guide.LimitAmount!.Value;
                var outcome = CategoryLimitProjection.Project(
                    limit, spendByCategory.GetValueOrDefault(guide.CategoryName, CategorySpendBuilder.Empty), start, end, today);

                results.Add(new AiCategoryLimitProgress(
                    key, guide.CategoryName, limit, outcome.Spent, limit - outcome.Spent, outcome.Committed, outcome.Projected,
                    limit > 0 ? (double)(outcome.Spent / limit) : 0d, outcome.Status, isComplete, observedThrough, outcome.Confidence));
            }
        }
        return results;
    }
}
