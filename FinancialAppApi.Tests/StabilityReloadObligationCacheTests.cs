using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests;

/// <summary>
/// The cache carries obligation identities across cycle boundaries. Without them the next cycle
/// replays against a single anonymous entry and cannot tell a partly-repaid drawdown from one
/// already put back in full, which is what let settled drawdowns keep inflating the reported ask.
/// </summary>
public class StabilityReloadObligationCacheTests
{
    [Fact]
    public void RoundTrip_PreservesPostingOrderIdentityAmountsAndDate()
    {
        var serialized = StabilityReloadObligationCache.Serialize(
        [
            // Both are on the same ledger date, but z-first was posted first. Sorting by id here
            // would swap them and make the next cycle settle the wrong transaction.
            new ReloadObligation("z-first", 100m, 40.55m, new DateOnly(2026, 7, 1)),
            new ReloadObligation("a-second", 80m, 80m, new DateOnly(2026, 7, 1))
        ]);

        var restored = StabilityReloadObligationCache.Deserialize(serialized).Obligations!;

        Assert.Equal(["z-first", "a-second"], restored.Select(item => item.TransactionId));
        Assert.Equal((100m, 40.55m), (restored[0].OriginalAmount, restored[0].RemainingAmount));
        Assert.Equal(new DateOnly(2026, 7, 1), restored[0].Date);
    }

    [Fact]
    public void Serialize_DropsSettledObligationsAndStoresNothingWhenAllAreSettled()
    {
        var mixed = StabilityReloadObligationCache.Serialize(
        [
            new ReloadObligation("settled", 100m, 0m, new DateOnly(2026, 7, 1)),
            new ReloadObligation("owing", 80m, 80m, new DateOnly(2026, 7, 2))
        ]);
        Assert.Equal(["owing"], StabilityReloadObligationCache.Deserialize(mixed).Obligations!
            .Select(item => item.TransactionId));

        Assert.Null(StabilityReloadObligationCache.Serialize(
            [new ReloadObligation("settled", 100m, 0m, new DateOnly(2026, 7, 1))]));
        Assert.Null(StabilityReloadObligationCache.Serialize(null));
    }

    [Fact]
    public void Deserialize_DropsSettledObligations()
    {
        const string mixed = """{"obligations":[{"transactionId":"settled","originalAmount":100,"remainingAmount":0,"date":"2026-07-01"},{"transactionId":"owing","originalAmount":80,"remainingAmount":80,"date":"2026-07-02"}]}""";
        const string settledOnly = """{"obligations":[{"transactionId":"settled","originalAmount":100,"remainingAmount":0,"date":"2026-07-01"}]}""";

        Assert.Equal(["owing"], StabilityReloadObligationCache.Deserialize(mixed).Obligations!.Select(item => item.TransactionId));
        // Nothing left owing is "no identities", never an empty list claiming nothing is owed.
        Assert.Null(StabilityReloadObligationCache.Deserialize(settledOnly).Obligations);
    }

    /// <summary>
    /// Unreadable cached state must fall back to the aggregate rather than claim nothing is owed.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    // The shape before corrections were carried: a server still on it may write one during a deploy.
    [InlineData("""[{"transactionId":"owing","originalAmount":80,"remainingAmount":80,"date":"2026-07-02"}]""")]
    public void Deserialize_FailsClosedToNull(string? cached)
    {
        Assert.Null(StabilityReloadObligationCache.Deserialize(cached).Obligations);
    }

    [Fact]
    public void OpeningState_KeepsTheAggregateAuthoritativeAndAddsIdentities()
    {
        var withIdentities = StabilityReloadObligationCache.OpeningState(
            180m,
            new DateOnly(2026, 6, 1),
            StabilityReloadObligationCache.Serialize(
                [new ReloadObligation("carried", 300m, 180m, new DateOnly(2026, 6, 1))]));

        Assert.Equal(180m, withIdentities.Outstanding);
        Assert.Equal(new DateOnly(2026, 6, 1), withIdentities.OldestOutstandingDate);
        Assert.Equal(300m, withIdentities.Obligations!.Single().OriginalAmount);

        var withoutIdentities = StabilityReloadObligationCache.OpeningState(
            180m, new DateOnly(2026, 6, 1), null);
        Assert.Equal(180m, withoutIdentities.Outstanding);
        Assert.Null(withoutIdentities.Obligations);
    }

    [Fact]
    public void OpeningState_DropsDetailThatDoesNotAccountForTheAuthoritativeAggregate()
    {
        var opening = StabilityReloadObligationCache.OpeningState(
            180m,
            new DateOnly(2026, 6, 1),
            StabilityReloadObligationCache.Serialize(
                [new ReloadObligation("stale", 500m, 300m, new DateOnly(2026, 6, 1))]));

        Assert.Equal(180m, opening.Outstanding);
        Assert.Null(opening.Obligations);

        var replay = StabilityReloadLedger.Replay(
            opening,
            openingBalance: 0m,
            target: 0m,
            [new ReloadMovement(new DateOnly(2026, 7, 5), 50m, 50m, false, "repayment")]);
        Assert.Equal(130m, replay.Outstanding);
    }

    [Fact]
    public void NextCycleRepayment_PreservesSameDayPostingOrder()
    {
        var opening = StabilityReloadObligationCache.OpeningState(
            180m,
            new DateOnly(2026, 6, 1),
            StabilityReloadObligationCache.Serialize(
            [
                new ReloadObligation("z-first", 100m, 100m, new DateOnly(2026, 6, 1)),
                new ReloadObligation("a-second", 80m, 80m, new DateOnly(2026, 6, 1))
            ]));

        var replay = StabilityReloadLedger.Replay(
            opening,
            openingBalance: 0m,
            target: 0m,
            [new ReloadMovement(new DateOnly(2026, 7, 5), 120m, 120m, false, "repayment")]);
        var byId = replay.Obligations!.ToDictionary(item => item.TransactionId);

        // Each gets its share for the cycle (33.34 and 26.67), and the other 59.99 goes to the one
        // posted first.
        Assert.Equal(6.67m, byId["z-first"].RemainingAmount);
        Assert.Equal(53.33m, byId["a-second"].RemainingAmount);
        Assert.Equal(180m, replay.OpenMarkedTotal);
        Assert.Equal(120m, replay.OpenRepaidTotal);
    }

    [Fact]
    public void OpeningState_CarriesCorrectionsOnlyWithTheWithdrawalsTheyCountAgainst()
    {
        var cached = StabilityReloadObligationCache.Serialize(
            [new ReloadObligation("owing", 300m, 180m, new DateOnly(2026, 6, 1))], corrections: 45.5m);

        Assert.Equal(45.5m, StabilityReloadObligationCache.OpeningState(180m, new DateOnly(2026, 6, 1), cached).Corrections);
        // Detail that does not add up to the amount owed is discarded whole.
        Assert.Equal(0m, StabilityReloadObligationCache.OpeningState(200m, new DateOnly(2026, 6, 1), cached).Corrections);
        Assert.Null(StabilityReloadObligationCache.Serialize([], corrections: 45.5m));
    }

    /// <summary>
    /// A cached obligation that is still owing keeps its original amount, so the cycle after it is
    /// carried still reports the full drawdown and what has gone back against it -- not just the
    /// remainder as an apparently untouched obligation.
    /// </summary>
    [Fact]
    public void CarriedObligation_ReportsItsOriginalAmountAfterTheBoundary()
    {
        var opening = StabilityReloadObligationCache.OpeningState(
            180m,
            new DateOnly(2026, 6, 1),
            StabilityReloadObligationCache.Serialize(
                [new ReloadObligation("carried", 300m, 180m, new DateOnly(2026, 6, 1))]));

        var state = StabilityReloadLedger.Replay(
            opening,
            openingBalance: 0m,
            target: 0m,
            [new ReloadMovement(new DateOnly(2026, 7, 5), 50m, 50m, false, "repayment")]);

        Assert.Equal(130m, state.Outstanding);
        Assert.Equal(300m, state.OpenMarkedTotal);
        Assert.Equal(170m, state.OpenRepaidTotal);
        Assert.Equal(state.Outstanding, state.OpenMarkedTotal - state.OpenRepaidTotal);
    }
}
