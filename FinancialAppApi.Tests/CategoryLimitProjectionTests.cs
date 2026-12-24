using FinancialAppApi.Models;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

// Projection math cases live in Parity/CategoryLimitProjectionParityTests (category-limit-projection.cases.json).
// Keep backend-specific EffectiveGuides and CategorySpendBuilder coverage here.
public class CategoryLimitProjectionTests
{
    // Projected is above the limit too, so this also proves "reached" is reported ahead of "watch".
    [Fact]
    public void SpendingExactlyTheLimitIsReachedNotComfortablyWithin()
    {
        var start = new DateOnly(2026, 9, 1);
        var outcome = CategoryLimitProjection.Project(
            500m, new CategoryLimitSpend(200m, 300m, 6, 0m), start, new DateOnly(2026, 9, 30), start.AddDays(28));

        Assert.True(outcome.Projected > 500m);
        Assert.Equal(CategoryLimitProjection.LimitReached, outcome.Status);
    }

    [Fact]
    public void AnOutflowDatedAfterTodayIsCommittedNotPartOfThePace()
    {
        var start = new DateOnly(2026, 9, 1);
        var end = new DateOnly(2026, 9, 30);
        var today = new DateOnly(2026, 9, 10);
        var spend = CategorySpendBuilder.Build(
            [
                new CategorySpendRow(new DateOnly(2026, 9, 2), "Food", -50m, null),
                new CategorySpendRow(new DateOnly(2026, 9, 25), "Food", -200m, null),
            ],
            new Dictionary<string, decimal>(),
            today)["Food"];

        Assert.Equal(50m, spend.NonRecurringSpent);
        Assert.Equal(200m, spend.Committed);
        var outcome = CategoryLimitProjection.Project(1000m, spend, start, end, today);
        Assert.Equal(50m, outcome.Spent);
    }

    [Fact]
    public void AGuideOfARemovedCategoryAppliesToPastCyclesOnly()
    {
        // Effective since an earlier cycle; the category has since been removed. The AI calculator
        // used to keep it in the current cycle because the guide itself started in the past.
        CategorySpendingGuide[] guides = [new() { Id = "g", CategoryName = "Coffee", EffectiveFromCycleKey = "2026-01", LimitAmount = 150m }];
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Assert.Single(CategoryLimitProjection.EffectiveGuides(guides, types, "2026-05", "2026-09"));
        Assert.Empty(CategoryLimitProjection.EffectiveGuides(guides, types, "2026-09", "2026-09"));
    }
}
