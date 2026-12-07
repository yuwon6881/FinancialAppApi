using System.Net;
using FinancialAppApi.Controllers;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Investments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FinancialAppApi.Tests;

/// <summary>
/// A split changes how many units a position holds without moving money: the cost basis, cash,
/// and realised gains stay put, so the cost of each unit changes instead. Prices are stored as
/// traded, so the units held on a date times that date's close is the position's value on both
/// sides of the split.
/// </summary>
public sealed class InvestmentSplitTests
{
    private readonly InvestmentAccountingService _accounting = new();
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _instrumentId = Guid.NewGuid();
    private readonly InvestmentInstrument _instrument = new() { Symbol = "SPLT", Name = "Split share", Type = "Stock", Currency = "USD" };

    [Fact]
    public void ATwoForOneSplitDoublesUnitsAndKeepsCostBasisAndCash()
    {
        var buy = Tx("Buy", new DateOnly(2024, 1, 2), units: 10, price: 100);
        var split = Split(new DateOnly(2024, 6, 10), from: 1, to: 2);
        var sell = Tx("Sell", new DateOnly(2024, 9, 2), units: 5, price: 60);

        var position = Assert.Single(_accounting.Calculate([buy, split, sell]).Positions);

        Assert.Equal(15m, position.Units);
        // 1000 of basis over 20 units: each unit sold carried 50.
        Assert.Equal(750m, position.CostBasisNative);
        Assert.Equal(50m, position.RealisedNative);
        Assert.Equal(700m, position.NetContributionsNative);
        Assert.Equal(0m, InvestmentAccountingService.CashDelta(split));
    }

    [Fact]
    public void AOneForTenReverseSplitDividesUnitsAndKeepsCostBasis()
    {
        var position = Assert.Single(_accounting.Calculate(
        [
            Tx("Buy", new DateOnly(2024, 1, 2), units: 100, price: 1),
            Split(new DateOnly(2024, 3, 1), from: 10, to: 1),
        ]).Positions);

        Assert.Equal(10m, position.Units);
        Assert.Equal(100m, position.CostBasisNative);
        Assert.Equal(0m, position.RealisedNative);
    }

    [Fact]
    public void AnUnevenRatioRoundsUnitsToStoredPrecisionSoASnapshotResumeMatchesAFullReplay()
    {
        var before = new[] { Tx("Buy", new DateOnly(2024, 1, 2), units: 100, price: 3) };
        var after = new[]
        {
            Split(new DateOnly(2024, 2, 1), from: 3, to: 1),
            Tx("Sell", new DateOnly(2024, 3, 1), units: 33.3333333333m, price: 10),
        };

        var full = Assert.Single(_accounting.Calculate([.. before, .. after]).Positions);
        var opening = _accounting.Calculate(before).Positions;
        var resumed = Assert.Single(_accounting.Calculate(after, opening).Positions);

        Assert.Equal(0m, full.Units);
        Assert.Equal(0m, full.CostBasisNative);
        Assert.Equal(full, resumed);
    }

    [Fact]
    public void TradesOnTheSplitDateAreAlreadyInPostSplitUnits()
    {
        var date = new DateOnly(2024, 6, 10);
        // The buy was typed in before the split, but it traded at the post-split price.
        var sameDayBuy = Tx("Buy", date, units: 4, price: 50);
        sameDayBuy.CreatedAt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var split = Split(date, from: 1, to: 2);
        split.CreatedAt = sameDayBuy.CreatedAt.AddHours(1);

        var position = Assert.Single(_accounting.Calculate(
            [Tx("Buy", new DateOnly(2024, 1, 2), units: 10, price: 100), sameDayBuy, split]).Positions);

        Assert.Equal(24m, position.Units);
        Assert.Equal(1200m, position.CostBasisNative);
    }

    [Fact]
    public void ASplitWithNothingHeldIsRejected()
    {
        var error = Assert.Throws<InvestmentValidationException>(() => _accounting.Calculate(
            [Split(new DateOnly(2024, 6, 10), from: 1, to: 2)]));
        Assert.Contains("split", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheControllerRecordsASplitWithItsRatioAndRejectsAnInvalidOne()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var (account, instrument) = await SeedAsync(context);
        var controller = NewController(context);
        var buyDate = new DateOnly(2024, 1, 2);
        var splitDate = new DateOnly(2024, 6, 10);
        Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, instrument.Id, "Buy", buyDate, 10, 100, 1000, 0, 0))).Result);

        // Each request has its own context in the app; a refused one must not leave its row tracked here.
        BadRequestObjectResult Bad(ActionResult<InvestmentTransactionDto> result)
        {
            context.ChangeTracker.Clear();
            return Assert.IsType<BadRequestObjectResult>(result.Result);
        }
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", splitDate, null, null, null, 0, 0)));
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", splitDate, null, null, null, 0, 0, SplitFrom: 2, SplitTo: 2)));
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", splitDate, null, null, null, 1, 0, SplitFrom: 1, SplitTo: 2)));
        // Before the first buy, nothing is held to split.
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", buyDate.AddDays(-1), null, null, null, 0, 0, SplitFrom: 1, SplitTo: 2)));
        // A ratio on any other kind of activity is refused rather than silently dropped.
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Buy", buyDate, 1, 100, 100, 0, 0, SplitFrom: 1, SplitTo: 2)));

        // Units, price, and cash belong to trades; a split records only its ratio.
        Bad(await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", splitDate, 5, 3, 7, 0, 0, SplitFrom: 1, SplitTo: 2)));

        var created = Assert.IsType<InvestmentTransactionDto>(Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, instrument.Id, "split", splitDate, null, null, null, 0, 0, SplitFrom: 1, SplitTo: 2))).Result).Value);

        Assert.Equal("Split", created.Type);
        Assert.Equal(1m, created.SplitFrom);
        Assert.Equal(2m, created.SplitTo);
        Assert.Equal(0m, created.Units);
        Assert.Null(created.UnitPrice);
        Assert.Null(created.CashAmount);

        // Selling all twenty post-split units is now valid.
        Assert.IsType<CreatedResult>((await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Sell", splitDate.AddDays(5), 20, 55, 1100, 0, 0))).Result);
        // Deleting the split would leave that sale selling units never held.
        Assert.IsType<ConflictObjectResult>((await controller.DeleteTransaction(created.Id)).Result);
    }

    [Fact]
    public async Task ASplitSurvivesDeleteAndUndo()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var (account, instrument) = await SeedAsync(context);
        var controller = NewController(context);
        Assert.IsType<CreatedResult>((await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Buy", new DateOnly(2024, 1, 2), 10, 100, 1000, 0, 0))).Result);
        var split = Assert.IsType<InvestmentTransactionDto>(Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, instrument.Id, "Split", new DateOnly(2024, 6, 10), null, null, null, 0, 0, SplitFrom: 1, SplitTo: 4))).Result).Value);

        var snapshot = Assert.IsType<DeletedTransactionsSnapshot>(
            Assert.IsType<OkObjectResult>((await controller.DeleteTransaction(split.Id)).Result).Value);
        Assert.IsType<NoContentResult>(await controller.RestoreTransactions(snapshot));

        var restored = context.InvestmentTransactions.Single(value => value.Id == split.Id);
        Assert.Equal(1m, restored.SplitFrom);
        Assert.Equal(4m, restored.SplitTo);
    }

    [Fact]
    public async Task RecordingASplitRefetchesOlderPricesThatMayHaveBeenStoredAdjusted()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var (account, instrument) = await SeedAsync(context);
        var splitDate = new DateOnly(2024, 6, 10);
        var fetchedBeforeSplit = new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var fetchedAfterSplit = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        context.MarketPriceBars.AddRange(
            // Kept fresh day by day before the split: as traded, nothing to fix.
            Bar(new DateOnly(2024, 2, 1), 100, fetchedBeforeSplit),
            // Backfilled after the split, when the provider adjusted it: refetch.
            Bar(new DateOnly(2024, 4, 1), 25, fetchedAfterSplit),
            // On or after the split date, an adjusted and an as-traded close are the same.
            Bar(splitDate, 26, fetchedAfterSplit));
        context.MarketSeriesCoverages.Add(new MarketSeriesCoverage
        {
            Provider = ProviderId, Kind = MarketSeriesKinds.Price, SeriesKey = ExternalId,
            CoveredFrom = new DateOnly(2023, 12, 1), CheckedAt = fetchedAfterSplit,
        });
        await context.SaveChangesAsync();
        var controller = NewController(context);
        Assert.IsType<CreatedResult>((await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Buy", new DateOnly(2024, 1, 2), 10, 100, 1000, 0, 0))).Result);

        Assert.IsType<CreatedResult>((await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Split", splitDate, null, null, null, 0, 0, SplitFrom: 1, SplitTo: 4))).Result);

        Assert.Equal(
            [new DateOnly(2024, 2, 1), splitDate],
            context.MarketPriceBars.OrderBy(value => value.MarketDate).Select(value => value.MarketDate).ToList());
        // The next refresh asks the provider again for everything before the split.
        Assert.Equal(splitDate, context.MarketSeriesCoverages.Single().CoveredFrom);
    }

    [Fact]
    public async Task ASplitReachesBackToTheFirstMonthEndBecauseOlderPricesMayBeRefetched()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var (account, instrument) = await SeedAsync(context);
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = instrument.Id, Instrument = instrument, Type = "Buy",
            TradeDate = new DateOnly(2024, 1, 2), Units = 10, UnitPrice = 100, CashAmount = 1000,
        });
        await context.SaveChangesAsync();
        context.InvestmentPeriodSnapshots.AddRange(
            new InvestmentPeriodSnapshot { PeriodEnd = new DateOnly(2024, 1, 31) },
            new InvestmentPeriodSnapshot { PeriodEnd = new DateOnly(2024, 7, 31) });
        await context.SaveChangesAsync();

        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = instrument.Id, Instrument = instrument, Type = "Split",
            TradeDate = new DateOnly(2024, 6, 10), SplitFrom = 1, SplitTo = 2,
        });
        await context.SaveChangesAsync();

        Assert.Empty(context.InvestmentPeriodSnapshots);
    }

    [Fact]
    public async Task TheFundPriceChartShowsEarlierPricesInPostSplitTerms()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var (account, instrument) = await SeedAsync(context);
        var other = new InvestmentAccount { Name = "Second broker", BaseCurrency = "USD" };
        context.InvestmentAccounts.Add(other);
        var splitDate = new DateOnly(2024, 6, 10);
        InvestmentTransaction Trade(InvestmentAccount owner, string type, DateOnly date) => new()
        {
            AccountId = owner.Id, InstrumentId = instrument.Id, Instrument = instrument, Type = type, TradeDate = date,
            Units = type == "Buy" ? 10 : 0, UnitPrice = type == "Buy" ? 100 : null, CashAmount = type == "Buy" ? 1000 : null,
            SplitFrom = type == "Split" ? 1 : null, SplitTo = type == "Split" ? 4 : null,
        };
        // Held in two brokers, the same split is recorded in each; prices adjust once.
        context.InvestmentTransactions.AddRange(
            Trade(account, "Buy", new DateOnly(2024, 1, 2)), Trade(other, "Buy", new DateOnly(2024, 1, 2)),
            Trade(account, "Split", splitDate), Trade(other, "Split", splitDate));
        context.MarketPriceBars.AddRange(
            Bar(new DateOnly(2024, 1, 2), 100, DateTime.UtcNow),
            Bar(splitDate.AddDays(-1), 120, DateTime.UtcNow),
            Bar(splitDate, 30, DateTime.UtcNow));
        await context.SaveChangesAsync();

        var history = await new InstrumentHistoryService(context, _accounting, new SplitProvider())
            .GetAsync(instrument.Id, "all", CancellationToken.None);

        Assert.NotNull(history);
        Assert.Equal([25m, 30m, 30m], history.Points.Select(point => point.Price));
        Assert.Equal(25m, history.LowPrice);
        Assert.Equal(30m, history.HighPrice);
        Assert.Equal(80m, history.Units);
        Assert.Equal(25m, history.AverageCostNative);
    }

    [Fact]
    public async Task TwelveDataPricesAreRequestedAsTraded()
    {
        var handler = new RecordingHandler();
        var provider = new TwelveDataMarketDataProvider(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.example.test") },
            Options.Create(new TwelveDataMarketDataOptions { ApiKey = "test-key" }));

        await provider.GetDailySeriesAsync(new MarketInstrumentReference(provider.Descriptor.Id, "AAPL|XNGS"), new DateOnly(2020, 1, 1), CancellationToken.None);
        await provider.GetFxSeriesAsync("USD", "MYR", new DateOnly(2020, 1, 1), CancellationToken.None);

        Assert.Contains("adjust=none", handler.Requests[0].Query, StringComparison.Ordinal);
        Assert.DoesNotContain("adjust=", handler.Requests[1].Query, StringComparison.Ordinal);
    }

    private const string ProviderId = "split-test";
    private const string ExternalId = "SPLT|";

    private static MarketPriceBar Bar(DateOnly date, decimal close, DateTime fetchedAt) => new()
    {
        Provider = ProviderId, ExternalInstrumentId = ExternalId, Symbol = "SPLT", Mic = "", MarketDate = date, Close = close, FetchedAt = fetchedAt,
    };

    private static async Task<(InvestmentAccount Account, InvestmentInstrument Instrument)> SeedAsync(Database.AppDbContext context)
    {
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var instrument = new InvestmentInstrument { Symbol = "SPLT", Name = "Split share", Type = "Stock", Currency = "USD", ProviderSymbol = "SPLT" };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(instrument);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow { AccountId = account.Id, Currency = "USD", Type = "Deposit", Amount = 100_000, Date = new DateOnly(2023, 12, 1) });
        await context.SaveChangesAsync();
        return (account, instrument);
    }

    private InvestmentTransaction Tx(string type, DateOnly date, decimal units = 0, decimal? price = null) => new()
    {
        AccountId = _account, InstrumentId = _instrumentId, Instrument = _instrument, Type = type, TradeDate = date,
        Units = units, UnitPrice = price, CashAmount = price * units,
        CreatedAt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
    };

    private InvestmentTransaction Split(DateOnly date, decimal from, decimal to) => new()
    {
        AccountId = _account, InstrumentId = _instrumentId, Instrument = _instrument, Type = "Split", TradeDate = date,
        SplitFrom = from, SplitTo = to, CreatedAt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
    };

    private static InvestmentsController NewController(Database.AppDbContext context)
    {
        var provider = new SplitProvider();
        var accounting = new InvestmentAccountingService();
        var options = Options.Create(new MarketDataOptions { ActiveProvider = provider.Descriptor.Id });
        return new InvestmentsController(
            context,
            new InvestmentPortfolioService(context, accounting, provider),
            accounting,
            new InvestmentHistoryValidationService(context, accounting),
            new InstrumentHistoryService(context, accounting, provider),
            new InvestmentQueryService(context),
            new InvestmentMarketDataService(context, provider, options, NullLogger<InvestmentMarketDataService>.Instance),
            provider,
            new InvestmentSnapshotService(
                context, accounting, provider,
                new FinancialClock(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Financial:TimeZoneId"] = "UTC" }).Build()),
                NullLogger<InvestmentSnapshotService>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class SplitProvider : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            ProviderId, "Split test provider", true, MarketDataCapabilities.RequiredForActivation, new MarketDataQuotaPolicy(10, 100, 100));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => throw new NotSupportedException("Recording a split never calls the provider.");
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => throw new NotSupportedException("Recording a split never calls the provider.");
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic)
            => string.IsNullOrWhiteSpace(symbol) ? null : new(ProviderId, $"{symbol}|{mic}");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"values":[{"datetime":"2026-01-02","close":"4.25"}]}"""),
            });
        }
    }
}
