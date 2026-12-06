using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public sealed record CategoryGuideSnapshot(string Id, string CategoryName, string EffectiveFromCycleKey, decimal? LimitAmount);

internal static class CategorySpendingGuideWriter
{
    public static async Task<string> CurrentCycleKeyAsync(AppDbContext context, FinancialClock clock)
    {
        var cycleDay = await context.FinancialSettings.AsNoTracking()
            .Select(setting => (int?)setting.CycleDay).FirstOrDefaultAsync()
            ?? FinancialConstants.DefaultCycleDay;
        var (year, month) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(clock.Today, cycleDay);
        return $"{year:D4}-{month:D2}";
    }

    public static async Task UpsertAsync(
        AppDbContext context, FinancialClock clock, string categoryName, decimal? limitAmount)
    {
        var cycleKey = await CurrentCycleKeyAsync(context, clock);
        var guide = context.CategorySpendingGuides.Local.FirstOrDefault(item =>
                item.CategoryName == categoryName && item.EffectiveFromCycleKey == cycleKey)
            ?? await context.CategorySpendingGuides.FirstOrDefaultAsync(item =>
                item.CategoryName == categoryName && item.EffectiveFromCycleKey == cycleKey);
        if (guide != null)
        {
            guide.LimitAmount = limitAmount;
            return;
        }

        context.CategorySpendingGuides.Add(new CategorySpendingGuide
        {
            Id = $"guide-{Guid.NewGuid():N}",
            CategoryName = categoryName,
            EffectiveFromCycleKey = cycleKey,
            LimitAmount = limitAmount,
        });
    }

    /// <summary>
    /// A merge moves every past entry of <paramref name="source"/> under <paramref name="target"/>,
    /// so past cycles are restated: the target's limit in each earlier cycle becomes both limits
    /// added together. Otherwise a January that stayed inside both limits would read as over the
    /// destination's. Returns the cycle key and the rows as they were, for Undo.
    /// </summary>
    public static async Task<(string CycleKey, List<CategoryGuideSnapshot> Before)> FoldPastIntoAsync(
        AppDbContext context, FinancialClock clock, string source, string target)
    {
        var cycleKey = await CurrentCycleKeyAsync(context, clock);
        var past = await PastRowsAsync(context, [source, target], cycleKey);
        var sourceRows = past.Where(row => Same(row.CategoryName, source)).ToList();
        if (sourceRows.Count == 0) return (cycleKey, []);
        var targetRows = past.Where(row => Same(row.CategoryName, target)).ToList();
        var before = past.Select(Snapshot).ToList();
        var targetCurrent = EffectiveAt(targetRows, cycleKey);

        var combined = past.Select(row => row.EffectiveFromCycleKey).Distinct().Order(StringComparer.Ordinal)
            .Select(key => (Key: key, Limit: Add(EffectiveAt(sourceRows, key), EffectiveAt(targetRows, key))))
            .ToList();
        context.CategorySpendingGuides.RemoveRange(sourceRows);
        foreach (var (key, limit) in combined)
        {
            var row = targetRows.FirstOrDefault(item => item.EffectiveFromCycleKey == key);
            if (row != null)
            {
                row.LimitAmount = limit;
                continue;
            }
            context.CategorySpendingGuides.Add(new CategorySpendingGuide
            {
                Id = $"guide-{Guid.NewGuid():N}",
                CategoryName = targetRows.FirstOrDefault()?.CategoryName ?? target,
                EffectiveFromCycleKey = key,
                LimitAmount = limit,
            });
        }
        // Rewriting a past row would otherwise carry the combined figure into the current cycle.
        // The destination keeps the limit it has today unless it already has its own row for it.
        var currentRow = context.CategorySpendingGuides.Local.FirstOrDefault(item =>
                Same(item.CategoryName, target) && item.EffectiveFromCycleKey == cycleKey)
            ?? await context.CategorySpendingGuides.FirstOrDefaultAsync(item =>
                item.CategoryName.ToLower() == target.ToLower() && item.EffectiveFromCycleKey == cycleKey);
        if (currentRow == null && targetRows.Count > 0)
        {
            context.CategorySpendingGuides.Add(new CategorySpendingGuide
            {
                Id = $"guide-{Guid.NewGuid():N}",
                CategoryName = targetRows[0].CategoryName,
                EffectiveFromCycleKey = cycleKey,
                LimitAmount = targetCurrent,
            });
        }
        return (cycleKey, before);
    }

    /// <summary>Puts the past-cycle rows of the named categories back exactly as they were.</summary>
    public static async Task RestorePastAsync(
        AppDbContext context, IReadOnlyList<string> names, string cycleKey, IReadOnlyList<CategoryGuideSnapshot> before)
    {
        var current = await PastRowsAsync(context, names, cycleKey);
        var byId = before.ToDictionary(item => item.Id, StringComparer.Ordinal);
        // Same ids are updated in place: removing and re-adding one key in a single save fails.
        foreach (var row in current)
        {
            if (byId.TryGetValue(row.Id, out var original))
            {
                row.CategoryName = original.CategoryName;
                row.EffectiveFromCycleKey = original.EffectiveFromCycleKey;
                row.LimitAmount = original.LimitAmount;
            }
            else
            {
                context.CategorySpendingGuides.Remove(row);
            }
        }
        var present = current.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var original in before.Where(item => !present.Contains(item.Id)))
        {
            context.CategorySpendingGuides.Add(new CategorySpendingGuide
            {
                Id = original.Id,
                CategoryName = original.CategoryName,
                EffectiveFromCycleKey = original.EffectiveFromCycleKey,
                LimitAmount = original.LimitAmount,
            });
        }
    }

    private static async Task<List<CategorySpendingGuide>> PastRowsAsync(AppDbContext context, IReadOnlyList<string> names, string cycleKey)
    {
        var lowered = names.Select(name => name.ToLowerInvariant()).Distinct().ToList();
        return await context.CategorySpendingGuides
            .Where(guide => lowered.Contains(guide.CategoryName.ToLower()) && string.Compare(guide.EffectiveFromCycleKey, cycleKey) < 0)
            .ToListAsync();
    }

    private static decimal? EffectiveAt(IEnumerable<CategorySpendingGuide> rows, string key) =>
        rows.Where(row => string.CompareOrdinal(row.EffectiveFromCycleKey, key) <= 0)
            .OrderByDescending(row => row.EffectiveFromCycleKey, StringComparer.Ordinal)
            .FirstOrDefault()?.LimitAmount;

    // A cycle where only one side had a limit has untracked spending mixed in after the merge, so
    // no combined limit can describe it honestly; it stays untracked rather than gaining one.
    private static decimal? Add(decimal? left, decimal? right) =>
        left == null || right == null ? null : left.Value + right.Value;

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static CategoryGuideSnapshot Snapshot(CategorySpendingGuide row) =>
        new(row.Id, row.CategoryName, row.EffectiveFromCycleKey, row.LimitAmount);
}
