using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class FinancialService
{
    private const int ShortfallLookaheadDays = 7;

    // The warning follows today's due dates even when the dashboard is viewing an older cycle. It
    // stops at the end of today's own cycle, because the next one's bills are paid from income that
    // has still to arrive, unless one of those is due within the week.
    private async Task<List<object>> BuildAccountShortfallsAsync(
        FinancialBootstrapSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var today = _financialClock.Today;
        var cycleDay = snapshot.Cycle.CycleDay;
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        var cycleEnd = DateOnly.FromDateTime(CategoryAttributionService.GetCycleRange(year, monthIndex, cycleDay).end);
        var lookahead = today.AddDays(ShortfallLookaheadDays);
        var end = cycleEnd > lookahead ? cycleEnd : lookahead;

        // Use the same tagged payments for occurrence backfill and the remaining amount.
        var transactions = await _recurringOccurrenceLedger.LoadTaggedTransactionsAsync(today, end, cancellationToken);
        var occurrences = await _recurringOccurrenceLedger.GetRangeAsync(
            snapshot.ActiveRecurringPayments, today, end, transactions, cancellationToken);
        return RecurringAccountShortfallEvaluator.EvaluateShortfalls(
            occurrences,
            snapshot.ActiveRecurringPayments,
            snapshot.LedgerAccounts,
            snapshot.LedgerAccountBalances.Current,
            today,
            transactions);
    }

    private sealed record PendingRecurringItem(
        string RecurringPaymentId,
        string Category,
        string LedgerCategory,
        decimal Amount);

    private static List<PendingRecurringItem> BuildPendingRecurringItems(
        List<RecurringPaymentOccurrence> occurrences,
        IReadOnlyCollection<string> activePaymentIds,
        IReadOnlyCollection<Transaction>? transactions = null)
    {
        var nonDiscardedTxs = transactions?
            .Where(t => t.RecurringPaymentId != null && t.RecurringOccurrenceDate != null && !string.Equals(t.LedgerCategory, "Discarded", StringComparison.OrdinalIgnoreCase))
            .GroupBy(t => (PaymentId: t.RecurringPaymentId!, Date: t.RecurringOccurrenceDate!.Value))
            .ToDictionary(g => g.Key, g => g.Sum(t => Math.Abs(t.Amount))) ?? new();

        return occurrences
            .Where(occurrence => (occurrence.Status == RecurringOccurrenceStatus.Pending || occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid)
                && occurrence.ScheduledAmount.HasValue
                && activePaymentIds.Contains(occurrence.RecurringPaymentId))
            .Select(occurrence =>
            {
                var scheduled = Math.Abs(occurrence.ScheduledAmount!.Value);
                var paid = nonDiscardedTxs.GetValueOrDefault((occurrence.RecurringPaymentId, occurrence.OccurrenceDate));
                var remaining = Math.Max(0m, scheduled - paid);
                return new PendingRecurringItem(
                    occurrence.RecurringPaymentId,
                    occurrence.Category ?? string.Empty,
                    occurrence.LedgerCategory ?? string.Empty,
                    remaining);
            })
            .Where(item => item.Amount > 0m)
            .ToList();
    }

    private object BuildTodayPlanInsights(
        List<Transaction> activeCycleTxs,
        List<PendingRecurringItem> pendingRecurring,
        decimal essentialsRemaining,
        decimal unpaidEssentials,
        DateTime rangeStart,
        DateTime rangeEnd)
    {
        var nonRecurringEssentialsSpent = Math.Abs(activeCycleTxs
            .Where(transaction =>
                transaction.Amount < 0 &&
                TransactionReportSemantics.IsReportableOutflow(transaction) &&
                string.IsNullOrWhiteSpace(transaction.RecurringPaymentId) &&
                !string.Equals(transaction.Category, "Adjustment", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(transaction.LedgerCategory, "Essentials", StringComparison.OrdinalIgnoreCase))
            .Sum(transaction => transaction.Amount));

        var start = DateOnly.FromDateTime(rangeStart);
        var end = DateOnly.FromDateTime(rangeEnd);
        var today = _financialClock.Today;
        var totalDays = end.DayNumber - start.DayNumber + 1;
        var elapsedDays = today < start
            ? 0
            : today > end
                ? totalDays
                : today.DayNumber - start.DayNumber + 1;
        var remainingDaysAfterToday = today < start
            ? totalDays
            : today > end
                ? 0
                : Math.Max(0, totalDays - elapsedDays);
        var dailyAverage = elapsedDays > 0 ? nonRecurringEssentialsSpent / elapsedDays : 0m;
        var projectedEndingBalance = today > end
            ? essentialsRemaining
            : essentialsRemaining - unpaidEssentials - (dailyAverage * remainingDaysAfterToday);

        return new
        {
            unpaidRecurringCount = pendingRecurring.Count,
            unpaidRecurringTotal = ObfuscationHelper.Obfuscate(pendingRecurring.Sum(item => item.Amount)),
            unpaidEssentialsTotal = ObfuscationHelper.Obfuscate(unpaidEssentials),
            nonRecurringEssentialsSpent = ObfuscationHelper.Obfuscate(nonRecurringEssentialsSpent),
            nonRecurringEssentialsDailyAverage = ObfuscationHelper.Obfuscate(dailyAverage),
            projectedEssentialsEndingBalance = ObfuscationHelper.Obfuscate(projectedEndingBalance)
        };
    }

    private async Task<List<object>> BuildCategoryLimitProgressAsync(
        List<Transaction> activeCycleTxs,
        List<PendingRecurringItem> pendingRecurring,
        int activeYear,
        int activeMonthIndex,
        int cycleDay,
        DateTime rangeStart,
        DateTime rangeEnd,
        CancellationToken cancellationToken)
    {
        var cycleKey = $"{activeYear:D4}-{activeMonthIndex:D2}";
        var (currentCycleYear, currentCycleMonthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
            _financialClock.Today,
            cycleDay);
        var currentCycleKey = $"{currentCycleYear:D4}-{currentCycleMonthIndex:D2}";
        var categoryTypes = (await _context.TransactionCategories
                .AsNoTracking()
                .Select(category => new { category.Name, category.Type })
                .ToListAsync(cancellationToken))
            .GroupBy(category => category.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Type, StringComparer.OrdinalIgnoreCase);
        var allGuideVersions = await _context.CategorySpendingGuides
            .AsNoTracking()
            .Where(guide => string.Compare(guide.EffectiveFromCycleKey, cycleKey) <= 0)
            .ToListAsync(cancellationToken);
        var effectiveGuides = CategoryLimitProjection.EffectiveGuides(allGuideVersions, categoryTypes, cycleKey, currentCycleKey);

        if (effectiveGuides.Count == 0) return [];

        var start = DateOnly.FromDateTime(rangeStart);
        var end = DateOnly.FromDateTime(rangeEnd);
        var today = _financialClock.Today;
        var expenseTransactions = activeCycleTxs
            .Where(transaction =>
                transaction.Amount < 0 &&
                TransactionReportSemantics.IsReportableOutflow(transaction))
            .ToList();
        var pendingByCategory = pendingRecurring
            .GroupBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Amount), StringComparer.OrdinalIgnoreCase);
        var spendByCategory = CategorySpendBuilder.Build(
            expenseTransactions.Select(t => new CategorySpendRow(
                TransactionDate.ToDateOnly(t.Date), t.Category, t.Amount, t.RecurringPaymentId)),
            pendingByCategory,
            today);

        return effectiveGuides.Select(guide =>
        {
            var limit = guide.LimitAmount!.Value;
            var outcome = CategoryLimitProjection.Project(
                limit, spendByCategory.GetValueOrDefault(guide.CategoryName, CategorySpendBuilder.Empty), start, end, today);

            return (object)new
            {
                category = guide.CategoryName,
                limit = ObfuscationHelper.Obfuscate(limit),
                spent = ObfuscationHelper.Obfuscate(outcome.Spent),
                remaining = ObfuscationHelper.Obfuscate(limit - outcome.Spent),
                pendingCommitted = ObfuscationHelper.Obfuscate(outcome.Committed),
                projectedSpend = ObfuscationHelper.Obfuscate(outcome.Projected),
                percentUsed = limit > 0 ? (double)(outcome.Spent / limit) : 0d,
                status = outcome.Status,
                confidence = outcome.Confidence
            };
        }).ToList();
    }
}
