using FinancialAppApi.Models;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

public class CategoryLimitProjectionTests
{
    private static readonly DateOnly Start = new(2026, 9, 1);
    private static readonly DateOnly End = new(2026, 9, 30);

    private static CategoryLimitOutcome Project(decimal limit, CategoryLimitSpend spend, int day) =>
        CategoryLimitProjection.Project(limit, spend, Start, End, Start.AddDays(day - 1));

    [Fact]
    public void ASteadyPaceOverTheLimitWarns()
    {
        var outcome = Project(600m, new CategoryLimitSpend(0m, 400m, 8, 0m), day: 15);

        Assert.Equal(800m, outcome.Projected);
        Assert.Equal("Normal", outcome.Confidence);
        Assert.Equal(CategoryLimitProjection.Watch, outcome.Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void OnePurchaseIsTooLittleToWarnFrom(int day)
    {
        // RM100 on day 1 would project RM3,000 against RM600. That is a guess, not a warning.
        var outcome = Project(600m, new CategoryLimitSpend(0m, 100m, 1, 0m), day);

        Assert.Equal("Low", outcome.Confidence);
        Assert.Equal(CategoryLimitProjection.OnTrack, outcome.Status);
    }

    [Fact]
    public void CommittedBillsStillWarnWhileThePaceIsUncertain()
    {
        var outcome = Project(600m, new CategoryLimitSpend(0m, 100m, 1, 550m), day: 2);

        Assert.Equal(CategoryLimitProjection.Watch, outcome.Status);
    }

    [Fact]
    public void SpendingExactlyTheLimitIsReachedNotComfortablyWithin()
    {
        var outcome = Project(500m, new CategoryLimitSpend(200m, 300m, 6, 0m), day: 29);

        Assert.Equal(CategoryLimitProjection.LimitReached, outcome.Status);
    }

    [Fact]
    public void AFinishedCycleReportsWhatWasSpent()
    {
        var outcome = CategoryLimitProjection.Project(500m, new CategoryLimitSpend(0m, 450m, 9, 20m), Start, End, End.AddDays(3));

        Assert.Equal(450m, outcome.Projected);
        Assert.Equal(CategoryLimitProjection.OnTrack, outcome.Status);
    }

    [Fact]
    public void AnOutflowDatedAfterTodayIsCommittedNotPartOfThePace()
    {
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
        var outcome = CategoryLimitProjection.Project(1000m, spend, Start, End, today);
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
