using FinancialAppApi.Models;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

// Plain, transfer and no-match cases live in Parity/ParityFixtureTests (bucket-attribution.cases.json).
public class CategoryAttributionServiceTests
{
    [Fact]
    public void GetCycleRange_LabelsBothYearsWhenCycleCrossesNewYear()
    {
        var (_, _, label) = CategoryAttributionService.GetCycleRange(2026, 12, 28);

        Assert.Equal("Dec 28th, 2026 ~ Jan 27th, 2027", label);
    }

    [Fact]
    public void GetCycleRange_ClampsAdjacentStartsWithoutLeavingGaps()
    {
        var february = CategoryAttributionService.GetCycleRange(2026, 2, 31);
        var march = CategoryAttributionService.GetCycleRange(2026, 3, 31);

        Assert.Equal(new DateTime(2026, 2, 28), february.start);
        Assert.Equal(new DateTime(2026, 3, 30), february.end);
        Assert.Equal(february.end.AddDays(1), march.start);
    }

    // The fixture has no Growth or Rewards share, so every bucket is checked here.
    [Theory]
    [InlineData("Essentials", 500)]
    [InlineData("Growth", 250)]
    [InlineData("Stability", 150)]
    [InlineData("Rewards", 100)]
    public void GetCategoryAmount_AppliesIncomeSplitPercentage(string category, decimal expected)
    {
        var tx = new Transaction { LedgerCategory = "IncomeSplit:50,25,15,10", Amount = 1000m };

        Assert.Equal(expected, CategoryAttributionService.GetCategoryAmount(tx, category));
    }
}
