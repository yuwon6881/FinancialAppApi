using FinancialAppApi.Models;

namespace FinancialAppApi.Services;

/// <summary>One category's spending in one cycle, already filtered to reportable outflows.</summary>
public sealed record CategoryLimitSpend(
    decimal RecurringSpent,
    decimal NonRecurringSpent,
    int NonRecurringPurchases,
    // Bills still owed in the cycle, plus outflows dated after today: money already committed,
    // never part of the observed pace.
    decimal Committed);

public sealed record CategoryLimitOutcome(
    decimal Spent,
    decimal Committed,
    decimal Projected,
    string Status,
    // Normal | Low. Low means too little of the cycle (or too few purchases) has been seen for the
    // linear pace to mean much, so the status rests on committed money alone.
    string Confidence);

/// <summary>
/// The single spending-limit rule set. The dashboard, Ask AI and the frontend parity mirror
/// (<c>lib/categoryLimitProjection.ts</c>) must agree on which guide applies and what it says.
/// </summary>
public static class CategoryLimitProjection
{
    public const string OnTrack = "OnTrack";
    public const string Watch = "Watch";
    // Spent exactly the limit: nothing left, but not over.
    public const string LimitReached = "LimitReached";
    public const string Exceeded = "Exceeded";

    // Below either threshold a single purchase stretched across the cycle swings wildly
    // (RM100 on day 1 of 30 projects RM3,000).
    public const int MinimumObservedDays = 7;
    public const int MinimumPurchases = 3;

    /// <summary>
    /// The guide in force for <paramref name="cycleKey"/>. A past cycle keeps its historical guide
    /// even if the category was later removed or turned money-in; the current and future cycles
    /// track only categories that still accept money out.
    /// </summary>
    public static List<CategorySpendingGuide> EffectiveGuides(
        IEnumerable<CategorySpendingGuide> guideVersions,
        IReadOnlyDictionary<string, string> categoryTypes,
        string cycleKey,
        string currentCycleKey)
    {
        var isPast = string.CompareOrdinal(cycleKey, currentCycleKey) < 0;
        return guideVersions
            .Where(guide => string.CompareOrdinal(guide.EffectiveFromCycleKey, cycleKey) <= 0)
            .GroupBy(guide => guide.CategoryName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(guide => guide.EffectiveFromCycleKey, StringComparer.Ordinal).First())
            .Where(guide => guide.LimitAmount.HasValue)
            .Where(guide => isPast ||
                (categoryTypes.TryGetValue(guide.CategoryName, out var type) && CategoryFlowType.AllowsSpendingGuide(type)))
            .OrderBy(guide => guide.CategoryName, StringComparer.Ordinal)
            .ToList();
    }

    public static CategoryLimitOutcome Project(decimal limit, CategoryLimitSpend spend, DateOnly start, DateOnly end, DateOnly today)
    {
        var spent = spend.RecurringSpent + spend.NonRecurringSpent;
        var totalDays = end.DayNumber - start.DayNumber + 1;
        var elapsedDays = today < start ? 0 : today > end ? totalDays : today.DayNumber - start.DayNumber + 1;
        var isEnded = today > end;
        var certain = spent + spend.Committed;
        var lowConfidence = !isEnded && spend.NonRecurringSpent > 0 &&
            (elapsedDays < MinimumObservedDays || spend.NonRecurringPurchases < MinimumPurchases);
        var projected = isEnded
            ? spent
            : spend.RecurringSpent + spend.Committed +
              (elapsedDays > 0 ? spend.NonRecurringSpent / elapsedDays * totalDays : 0m);

        // Never project less than what is already spent or owed. A finished cycle reports what was spent.
        if (!isEnded && projected < certain) projected = certain;
        var basis = lowConfidence ? certain : projected;
        var status = spent > limit ? Exceeded
            : spent == limit ? LimitReached
            : basis > limit ? Watch
            : OnTrack;
        return new CategoryLimitOutcome(spent, spend.Committed, projected, status, lowConfidence ? "Low" : "Normal");
    }
}

public sealed record CategorySpendRow(DateOnly Date, string Category, decimal Amount, string? RecurringPaymentId);

/// <summary>Groups reportable outflows into what each category has spent, by kind.</summary>
public static class CategorySpendBuilder
{
    public static readonly CategoryLimitSpend Empty = new(0m, 0m, 0, 0m);

    public static Dictionary<string, CategoryLimitSpend> Build(
        IEnumerable<CategorySpendRow> outflows,
        IReadOnlyDictionary<string, decimal> pendingByCategory,
        DateOnly today)
    {
        var result = new Dictionary<string, CategoryLimitSpend>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in outflows.Where(row => row.Amount < 0))
        {
            var spend = result.GetValueOrDefault(row.Category, Empty);
            var amount = Math.Abs(row.Amount);
            // A row dated after today is scheduled, not spent: it counts toward the projection in
            // full but never toward the pace observed so far.
            spend = row.Date > today
                ? spend with { Committed = spend.Committed + amount }
                : string.IsNullOrWhiteSpace(row.RecurringPaymentId)
                    ? spend with { NonRecurringSpent = spend.NonRecurringSpent + amount, NonRecurringPurchases = spend.NonRecurringPurchases + 1 }
                    : spend with { RecurringSpent = spend.RecurringSpent + amount };
            result[row.Category] = spend;
        }
        foreach (var (category, pending) in pendingByCategory)
        {
            var spend = result.GetValueOrDefault(category, Empty);
            result[category] = spend with { Committed = spend.Committed + pending };
        }
        return result;
    }
}
