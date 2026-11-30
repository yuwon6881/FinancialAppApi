using FinancialAppApi.Models;
using FinancialAppApi.Services.Investments;

namespace FinancialAppApi.Tests;

/// <summary>
/// The long-range history is derived from month-end snapshots alone: these pin each period's
/// return against what was at stake, the money-weighted yearly rate, the calendar-year and lifetime totals, the per-market split, and that an unknown
/// month leaves every period containing it unknown instead of zero.
/// </summary>
public sealed class InvestmentHistorySummarizerTests
{
    [Fact]
    public void MeasuresEachPeriodsGrowthAgainstWhatWasAtStake()
    {
        var rows = new List<InvestmentPeriodSnapshot>
        {
            // Dec 2030: 1,000 arrives mid-month (weighted half) and grows by 10.
            Total(2030, 12, opening: 0, closing: 1010, contributions: 1000, weighted: 500),
            // Jan 2031: no flows, +10%.
            Total(2031, 1, opening: 1010, closing: 1111, contributions: 0, weighted: 0),
            // Feb 2031: 500 added on day one (fully weighted), flat.
            Total(2031, 2, opening: 1111, closing: 1611, contributions: 500, weighted: 500),
        };

        var history = InvestmentHistorySummarizer.Summarize("sgd", rows);

        Assert.Equal("SGD", history.Currency);
        Assert.Equal([2031, 2030], history.Years.Select(year => year.Year).ToList());
        var y2030 = history.Years[1];
        Assert.True(y2030.IsFullYear);
        Assert.Equal(1m, y2030.ReturnPercent); // 10 / (0 + 1000)
        Assert.Equal(10m, y2030.Growth);
        var y2031 = history.Years[0];
        Assert.False(y2031.IsFullYear);
        Assert.Equal(new DateOnly(2031, 2, 28), y2031.PeriodEnd);
        Assert.Equal(1010m, y2031.OpeningValue);
        Assert.Equal(1611m, y2031.ClosingValue);
        Assert.Equal(500m, y2031.NetContributions);
        Assert.Equal(101m, y2031.Growth);
        Assert.Equal(6.6887m, y2031.ReturnPercent); // 101 / (1010 + 500)

        Assert.Equal(1500m, history.Lifetime.NetContributions);
        Assert.Equal(1611m, history.Lifetime.Value);
        Assert.Equal(111m, history.Lifetime.Growth);
        Assert.Equal(7.4m, history.Lifetime.CumulativeReturnPercent); // 111 / 1500
        Assert.Null(history.Lifetime.AnnualisedReturnPercent); // under a year is never extrapolated
        Assert.Equal([1000m, 1000m, 1500m], history.Months.Select(month => month.CumulativeContributions!.Value).ToList());
    }

    [Fact]
    public void AnnualisesOnlyOnceAFullYearExists()
    {
        var rows = new List<InvestmentPeriodSnapshot>();
        decimal value = 1000;
        for (var month = 1; month <= 24; month++)
        {
            var opening = month == 1 ? 0 : value;
            var contributions = month == 1 ? 1000m : 0m;
            var closing = month == 1 ? 1000m : value * 1.01m;
            rows.Add(Total(2030 + (month - 1) / 12, (month - 1) % 12 + 1, opening, closing, contributions, contributions));
            value = closing;
        }

        var fundedOn = new DateOnly(2030, 1, 1);
        var history = InvestmentHistorySummarizer.Summarize("USD", rows, [new(fundedOn, -1000)]);

        var years = (rows[^1].PeriodEnd.DayNumber - fundedOn.DayNumber) / 365d;
        var expected = (decimal)Math.Pow(Math.Pow(1.01, 23), 1 / years) - 1;
        Assert.Equal(Math.Round(expected * 100, 3), Math.Round(history.Lifetime.AnnualisedReturnPercent!.Value, 3));
    }

    [Fact]
    public void AnnualRateCountsOpposingFlowsThatNetToZero()
    {
        var rows = Enumerable.Range(1, 12).Select(month => month switch
        {
            1 => Total(2031, month, 0, 1000, 1000, 1000),
            12 => Total(2031, month, 1000, 1350, 0, 2000),
            _ => Total(2031, month, 1000, 1000, 0, 0),
        }).ToList();
        rows.Add(Total(2032, 1, 1350, 1350, 0, 0));
        var annual = InvestmentHistorySummarizer.Summarize("USD", rows, [
            new(new DateOnly(2031, 1, 1), -1000),
            new(new DateOnly(2031, 12, 1), -2000),
            new(new DateOnly(2031, 12, 31), 2000),
        ]).Lifetime.AnnualisedReturnPercent;

        Assert.NotNull(annual);
        Assert.InRange(annual.Value, 27m, 34m);
    }

    [Fact]
    public void AnUnknownMonthLeavesItsYearAndTheLifetimeUnknownButKeepsOtherYears()
    {
        var rows = new List<InvestmentPeriodSnapshot>
        {
            Total(2030, 12, opening: 0, closing: 1010, contributions: 1000, weighted: 500),
            Total(2031, 1, opening: 1010, closing: null, contributions: 0, weighted: 0,
                missing: "No price for VWRA on 2031-01-31."),
        };

        var history = InvestmentHistorySummarizer.Summarize("USD", rows);

        var y2031 = history.Years.Single(year => year.Year == 2031);
        Assert.Null(y2031.ReturnPercent);
        Assert.Null(y2031.Growth);
        Assert.Null(y2031.ClosingValue);
        Assert.False(y2031.IsComplete);
        Assert.Equal(["No price for VWRA on 2031-01-31."], y2031.MissingReasons);
        Assert.Equal(1m, history.Years.Single(year => year.Year == 2030).ReturnPercent);
        Assert.Null(history.Lifetime.CumulativeReturnPercent);
        Assert.False(history.Lifetime.IsComplete);
    }

    [Fact]
    public void SplitsGrowthByMarketFromTheMonthAMarketFirstHeldAnything()
    {
        var rows = new List<InvestmentPeriodSnapshot>
        {
            Total(2031, 1, opening: 0, closing: 1000, contributions: 1000, weighted: 1000),
            Segment(2031, 1, "USEquity", opening: 0, closing: 600, contributions: 600),
            Total(2031, 2, opening: 1000, closing: 1100, contributions: 0, weighted: 0),
            Segment(2031, 2, "USEquity", opening: 600, closing: 640, contributions: 0, cashResult: 15),
            Segment(2031, 2, "Bonds", opening: 0, closing: 410, contributions: 400),
        };

        var history = InvestmentHistorySummarizer.Summarize("USD", rows);

        var markets = history.Lifetime.Segments.ToDictionary(segment => segment.Segment);
        Assert.Equal(["Bonds", "USEquity"], markets.Keys.Order().ToList());
        Assert.Equal(400m, markets["Bonds"].NetContributions);
        Assert.Equal(10m, markets["Bonds"].Growth);
        Assert.Equal(2.5m, markets["Bonds"].ReturnPercent); // 10 / 400; Bonds idle in January
        Assert.Equal(55m, markets["USEquity"].Growth);
        Assert.Equal(600m, markets["USEquity"].NetContributions);
    }

    [Fact]
    public void MoneyArrivingOnTheLastDayHasNoCapitalExposure()
    {
        var history = InvestmentHistorySummarizer.Summarize("USD",
            [Total(2031, 1, opening: 0, closing: 1002, contributions: 1000, weighted: 0)]);

        Assert.Null(history.Months[0].ReturnPercent);
        Assert.Equal(0.2m, history.Years[0].ReturnPercent); // 2 / 1000
    }

    [Fact]
    public void AReturnNeverDisagreesInSignWithTheGrowthBesideIt()
    {
        // A small sum doubles, then a far larger sum arrives and loses: chained month returns
        // would read +96% for a period that lost money overall.
        var rows = new List<InvestmentPeriodSnapshot>
        {
            Total(2031, 1, opening: 0, closing: 200, contributions: 100, weighted: 100),
            Segment(2031, 1, "InternationalExUS", opening: 0, closing: 200, contributions: 100),
            Total(2031, 2, opening: 200, closing: 10000, contributions: 10000, weighted: 10000),
            Segment(2031, 2, "InternationalExUS", opening: 200, closing: 10000, contributions: 10000),
        };
        for (var month = 3; month <= 13; month++)
        {
            rows.Add(Total(2031 + (month - 1) / 12, (month - 1) % 12 + 1, opening: 10000, closing: 10000, contributions: 0, weighted: 0));
            rows.Add(Segment(2031 + (month - 1) / 12, (month - 1) % 12 + 1, "InternationalExUS", opening: 10000, closing: 10000, contributions: 0));
        }

        var history = InvestmentHistorySummarizer.Summarize("USD", rows, [
            new(new DateOnly(2031, 1, 1), -100),
            new(new DateOnly(2031, 2, 1), -10000),
        ]);

        var market = history.Lifetime.Segments.Single();
        Assert.Equal(-100m, market.Growth);
        Assert.True(market.ReturnPercent < 0);
        Assert.Equal(-100m, history.Lifetime.Growth);
        Assert.True(history.Lifetime.CumulativeReturnPercent < 0);
        Assert.True(history.Lifetime.AnnualisedReturnPercent < 0);
        Assert.True(history.Years.Single(year => year.Year == 2031).ReturnPercent < 0);
    }

    [Fact]
    public void NoSnapshotsIsAnEmptyHistoryNotZeroes()
    {
        var history = InvestmentHistorySummarizer.Summarize("USD", []);

        Assert.Empty(history.Years);
        Assert.Empty(history.Months);
        Assert.Null(history.Lifetime.Value);
        Assert.Null(history.Lifetime.NetContributions);
        Assert.Null(history.Lifetime.AsOf);
    }

    private static InvestmentPeriodSnapshot Total(
        int year, int month, decimal opening, decimal? closing, decimal contributions, decimal weighted, string? missing = null)
        => new()
        {
            PeriodEnd = InvestmentPeriodCalculator.MonthEnd(new DateOnly(year, month, 1)),
            Segment = InvestmentSnapshotSegments.Total,
            OpeningValue = opening,
            ClosingValue = closing,
            NetContributions = contributions,
            WeightedContributions = weighted,
            Dividends = 0,
            RealisedProfitLoss = 0,
            IsComplete = missing is null,
            MissingReason = missing,
        };

    private static InvestmentPeriodSnapshot Segment(int year, int month, string segment, decimal opening, decimal closing, decimal contributions, decimal cashResult = 0)
        => new()
        {
            PeriodEnd = InvestmentPeriodCalculator.MonthEnd(new DateOnly(year, month, 1)),
            Segment = segment,
            OpeningValue = opening,
            ClosingValue = closing,
            NetContributions = contributions,
            CashValue = cashResult,
            WeightedContributions = contributions / 2,
            IsComplete = true,
        };
}
