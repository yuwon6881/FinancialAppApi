using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>
/// A cycle is named after the month it starts in, so moving the start day later can put today in
/// the cycle before: on 10 December, going from the 1st to the 25th turns "2026-12" into "2026-11".
/// Anything already recorded under the later name would then wait for a cycle that has not begun.
/// </summary>
internal static class CycleStartDayChange
{
    public static async Task CarryCurrentCycleAsync(
        AppDbContext context, FinancialSetting setting, int previousCycleDay, DateOnly today, CancellationToken cancellationToken)
    {
        var currentKey = KeyOf(today, setting.CycleDay);
        if (string.CompareOrdinal(currentKey, KeyOf(today, previousCycleDay)) >= 0) return;

        // Left ahead of the current cycle, this would also skip the summary of the one now running.
        if (string.CompareOrdinal(setting.LastSummaryCycleSeen, currentKey) > 0)
        {
            setting.LastSummaryCycleSeen = currentKey;
        }

        await CarryLimitsAsync(context, currentKey, cancellationToken);
        await CarryAlertsAsync(context, currentKey, cancellationToken);
    }

    // The limits set for the days we are in stay in force, rather than disappearing until the
    // later cycle starts.
    private static async Task CarryLimitsAsync(AppDbContext context, string currentKey, CancellationToken cancellationToken)
    {
        var guides = await context.CategorySpendingGuides
            .Where(guide => string.Compare(guide.EffectiveFromCycleKey, currentKey) >= 0)
            .ToListAsync(cancellationToken);
        foreach (var versions in guides.GroupBy(guide => guide.CategoryName, StringComparer.Ordinal))
        {
            var latest = versions.MaxBy(guide => guide.EffectiveFromCycleKey, StringComparer.Ordinal)!;
            if (latest.EffectiveFromCycleKey == currentKey) continue;
            // An existing row is updated in place: two rows may not share a category and cycle.
            var kept = versions.FirstOrDefault(guide => guide.EffectiveFromCycleKey == currentKey) ?? latest;
            kept.LimitAmount = latest.LimitAmount;
            kept.EffectiveFromCycleKey = currentKey;
            context.CategorySpendingGuides.RemoveRange(versions.Where(guide => guide != kept));
        }
    }

    // A sent alert is recorded once per category and cycle. Those for these days move with them;
    // those of the month before go, or they would silence the cycle that now carries its name.
    private static async Task CarryAlertsAsync(AppDbContext context, string currentKey, CancellationToken cancellationToken)
    {
        var milestones = await context.CategoryLimitAlertMilestones
            .Where(milestone => string.Compare(milestone.CycleKey, currentKey) >= 0)
            .ToListAsync(cancellationToken);
        foreach (var sent in milestones.GroupBy(milestone => (milestone.CategoryName, milestone.Milestone)))
        {
            var isForTheseDays = sent.Any(milestone => milestone.CycleKey != currentKey);
            var kept = isForTheseDays
                ? sent.FirstOrDefault(milestone => milestone.CycleKey == currentKey) ?? sent.First()
                : null;
            if (kept != null) kept.CycleKey = currentKey;
            context.CategoryLimitAlertMilestones.RemoveRange(sent.Where(milestone => milestone != kept));
        }
    }

    private static string KeyOf(DateOnly date, int cycleDay)
    {
        var (year, month) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(date, cycleDay);
        return $"{year:D4}-{month:D2}";
    }
}
