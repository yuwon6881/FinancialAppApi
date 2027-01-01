using System.Text.Json;
using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.AI.Tools;
using FinancialAppApi.Services.Investments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FinancialAppApi.Tests;

/// <summary>
/// Focused regression tests pinning confirmed edge cases across investment splits, snapshots,
/// market data, constant currency, validation, AI tooling, and scan reconciliation.
/// </summary>
public sealed class InvestmentAuditRegressionTests
{
    private const string ProviderId = "test";
    private const string ExternalId = "NVDA|";

    [Fact]
    public async Task StockSplit_AdjustsPreviousCloseForDailyChangeAndPreSplitLatestBar()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var nvda = new InvestmentInstrument
        {
            Symbol = "NVDA", Name = "NVIDIA", Type = "Stock", Currency = "USD", ProviderSymbol = "NVDA",
        };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(nvda);
        await context.SaveChangesAsync();

        var friday = new DateOnly(2026, 6, 5);
        var thursday = new DateOnly(2026, 6, 4);
        var monday = new DateOnly(2026, 6, 8);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id, Currency = "USD", Type = "Deposit", Amount = 10_000, Date = new DateOnly(2026, 1, 2),
        });
        context.InvestmentTransactions.AddRange(
            new InvestmentTransaction
            {
                AccountId = account.Id, InstrumentId = nvda.Id, Instrument = nvda, Type = "Buy",
                TradeDate = new DateOnly(2026, 1, 5), Units = 10, UnitPrice = 1000, CashAmount = 10_000,
            },
            new InvestmentTransaction
            {
                AccountId = account.Id, InstrumentId = nvda.Id, Instrument = nvda, Type = "Split",
                TradeDate = monday, SplitFrom = 1, SplitTo = 10,
            });
        context.MarketPriceBars.AddRange(
            Bar(ExternalId, thursday, 1190m),
            Bar(ExternalId, friday, 1200m));
        await context.SaveChangesAsync();

        // Case 1: Split happened on Monday, before Monday's close has arrived.
        var clock = ClockOn(monday);
        var service = new InvestmentPortfolioService(context, new InvestmentAccountingService(), new StubProvider(), clock: clock);
        var beforeClose = await service.GetPortfolioAsync("1m", CancellationToken.None);
        var holdingBefore = Assert.Single(beforeClose.Holdings);
        Assert.Equal(100m, holdingBefore.Units);
        Assert.Equal(120m, holdingBefore.LatestPriceNative);
        Assert.Equal(12_000m, holdingBefore.ValueNative);
        Assert.Equal(100m, holdingBefore.DailyChangeNative);
        Assert.Equal(12_000m, beforeClose.Chart[^1].TotalValue);

        // Case 2: Monday closes flat at $120 (previous bar is Friday's unadjusted $1,200).
        context.MarketPriceBars.Add(Bar(ExternalId, monday, 120m));
        await context.SaveChangesAsync();
        var afterClose = await service.GetPortfolioAsync("1m", CancellationToken.None);
        var holdingAfter = Assert.Single(afterClose.Holdings);
        Assert.Equal(120m, holdingAfter.LatestPriceNative);
        Assert.Equal(12_000m, holdingAfter.ValueNative);
        Assert.Equal(0m, holdingAfter.DailyChangeNative);
        Assert.Equal(0m, afterClose.Summary.DailyChange);
    }

    [Fact]
    public async Task InstrumentHistory_EquivalentCrossAccountSplitRatiosAdjustPreSplitPricesOnce()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var a1 = new InvestmentAccount { Name = "Broker A", BaseCurrency = "USD" };
        var a2 = new InvestmentAccount { Name = "Broker B", BaseCurrency = "USD" };
        var aapl = new InvestmentInstrument
        {
            Symbol = "AAPL", Name = "Apple", Type = "Stock", Currency = "USD", ProviderSymbol = "AAPL",
        };
        context.InvestmentAccounts.AddRange(a1, a2);
        context.InvestmentInstruments.Add(aapl);
        await context.SaveChangesAsync();

        var splitDate = new DateOnly(2026, 6, 10);
        context.InvestmentTransactions.AddRange(
            new InvestmentTransaction { AccountId = a1.Id, InstrumentId = aapl.Id, Instrument = aapl, Type = "Buy", TradeDate = new DateOnly(2026, 1, 2), Units = 10, UnitPrice = 100, CashAmount = 1000 },
            new InvestmentTransaction { AccountId = a2.Id, InstrumentId = aapl.Id, Instrument = aapl, Type = "Buy", TradeDate = new DateOnly(2026, 1, 2), Units = 5, UnitPrice = 100, CashAmount = 500 },
            new InvestmentTransaction { AccountId = a1.Id, InstrumentId = aapl.Id, Instrument = aapl, Type = "Split", TradeDate = splitDate, SplitFrom = 1, SplitTo = 2 },
            new InvestmentTransaction { AccountId = a2.Id, InstrumentId = aapl.Id, Instrument = aapl, Type = "Split", TradeDate = splitDate, SplitFrom = 2, SplitTo = 4 });
        context.MarketPriceBars.AddRange(
            Bar("AAPL|", new DateOnly(2026, 6, 9), 100m),
            Bar("AAPL|", splitDate, 50m));
        await context.SaveChangesAsync();

        var history = await new InstrumentHistoryService(
                context, new InvestmentAccountingService(), new StubProvider(), ClockOn(new DateOnly(2026, 6, 12)))
            .GetAsync(aapl.Id, "1m", CancellationToken.None);

        Assert.NotNull(history);
        Assert.Equal([50m, 50m], history!.Points.Select(point => point.Price).ToList());
    }

    [Fact]
    public async Task Snapshots_StaleCompleteMonthRebuildsWhenNewerPriceBarArrives()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var voo = new InvestmentInstrument
        {
            Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
        };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(voo);
        await context.SaveChangesAsync();

        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id, Currency = "USD", Type = "Deposit", Amount = 1000, Date = new DateOnly(2031, 2, 1),
        });
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = voo.Id, Instrument = voo, Type = "Buy",
            TradeDate = new DateOnly(2031, 2, 5), Units = 10, UnitPrice = 100, CashAmount = 1000,
        });
        var oldFetch = DateTime.UtcNow.AddMinutes(-10);
        context.MarketPriceBars.Add(Bar("VOO|", new DateOnly(2031, 2, 20), 110m, oldFetch));
        await context.SaveChangesAsync();

        var service = new InvestmentSnapshotService(
            context, new InvestmentAccountingService(), new StubProvider(),
            ClockOn(new DateOnly(2031, 3, 15)), NullLogger<InvestmentSnapshotService>.Instance);

        var initial = await service.EnsureAsync(CancellationToken.None);
        var febInitial = initial.Single(row => row.PeriodEnd == new DateOnly(2031, 2, 28) && row.Segment == InvestmentSnapshotSegments.Total);
        Assert.True(febInitial.IsComplete);
        Assert.Equal(1100m, febInitial.ClosingValue);

        // The real Feb 28 close arrives later from market refresh.
        context.MarketPriceBars.Add(Bar("VOO|", new DateOnly(2031, 2, 28), 130m, DateTime.UtcNow.AddMinutes(1)));
        await context.SaveChangesAsync();

        var rebuilt = await service.EnsureAsync(CancellationToken.None);
        var febRebuilt = rebuilt.Single(row => row.PeriodEnd == new DateOnly(2031, 2, 28) && row.Segment == InvestmentSnapshotSegments.Total);
        Assert.True(febRebuilt.IsComplete);
        Assert.Equal(1300m, febRebuilt.ClosingValue);
    }

    [Fact]
    public async Task Snapshots_AreKeptWhenOnlyClosesAfterTheStoredMonthsArrive()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var voo = new InvestmentInstrument
        {
            Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
        };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(voo);
        await context.SaveChangesAsync();
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = voo.Id, Instrument = voo, Type = "Buy",
            TradeDate = new DateOnly(2031, 1, 5), Units = 10, UnitPrice = 100, CashAmount = 1000,
        });
        var oldFetch = DateTime.UtcNow.AddMinutes(-10);
        context.MarketPriceBars.AddRange(
            Bar("VOO|", new DateOnly(2031, 1, 31), 105m, oldFetch),
            Bar("VOO|", new DateOnly(2031, 2, 28), 110m, oldFetch));
        await context.SaveChangesAsync();
        var service = new InvestmentSnapshotService(
            context, new InvestmentAccountingService(), new StubProvider(),
            ClockOn(new DateOnly(2031, 3, 15)), NullLogger<InvestmentSnapshotService>.Instance);
        var before = (await service.EnsureAsync(CancellationToken.None)).Select(row => row.Id).ToList();

        // March is still open, so its closes say nothing about January or February.
        context.MarketPriceBars.Add(Bar("VOO|", new DateOnly(2031, 3, 14), 120m, DateTime.UtcNow.AddMinutes(1)));
        await context.SaveChangesAsync();
        Assert.Equal(before, (await service.EnsureAsync(CancellationToken.None)).Select(row => row.Id));

        // A February close that changed rebuilds February and leaves January alone.
        var february = context.MarketPriceBars.Single(bar => bar.MarketDate == new DateOnly(2031, 2, 28));
        february.Close = 130m;
        february.FetchedAt = DateTime.UtcNow.AddMinutes(1);
        await context.SaveChangesAsync();
        var after = await service.EnsureAsync(CancellationToken.None);
        Assert.Equal(
            before.Count(id => after.All(row => row.Id != id)),
            after.Count(row => row.PeriodEnd == new DateOnly(2031, 2, 28)));
        Assert.Equal(1300m, after.Single(row =>
            row.PeriodEnd == new DateOnly(2031, 2, 28) && row.Segment == InvestmentSnapshotSegments.Total).MarketValue);
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(98, true)]
    public async Task MarketData_ARereadCloseIsNewOnlyWhenItChanged(int storedClose, bool counted)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var voo = new InvestmentInstrument
        {
            Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
        };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(voo);
        await context.SaveChangesAsync();
        var friday = new DateOnly(2026, 8, 28);
        var tuesday = new DateOnly(2026, 9, 1);
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = voo.Id, Instrument = voo, Type = "Buy",
            TradeDate = friday, Units = 5, UnitPrice = 100, CashAmount = 500,
        });
        var firstFetch = new DateTime(2026, 9, 1, 22, 0, 0, DateTimeKind.Utc);
        context.MarketPriceBars.AddRange(Bar("VOO|", friday, storedClose, firstFetch), Bar("VOO|", tuesday, 102m, firstFetch));
        await context.SaveChangesAsync();

        await new InvestmentMarketDataService(
            context, new WeekendProvider(friday, tuesday),
            Options.Create(new MarketDataOptions { FreshnessMinutes = 1440 }),
            NullLogger<InvestmentMarketDataService>.Instance,
            clock: ClockOn(new DateOnly(2026, 9, 5))).RefreshAsync(CancellationToken.None);

        var bars = context.MarketPriceBars.OrderBy(bar => bar.MarketDate).ToList();
        Assert.Equal([99m, 102m], bars.Select(bar => bar.Close));
        Assert.Equal(counted, bars[0].FetchedAt > firstFetch);
        // The newest close always says when prices were last checked.
        Assert.True(bars[1].FetchedAt > firstFetch);
    }

    [Fact]
    public async Task SnapshotChart_ZeroBalanceUnratedCurrencyDoesNotHideKnownClosingValue()
    {
        var today = new DateOnly(2026, 12, 20);
        var start = new DateOnly(2025, 2, 1);

        async Task<InvestmentPortfolioDto> BuildAsync(bool withSnapshots)
        {
            await using var context = TestHelpers.NewInMemoryContext();
            context.FinancialSettings.Add(new FinancialSetting { Currency = "SGD" });
            var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
            var voo = new InvestmentInstrument
            {
                Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
            };
            context.InvestmentAccounts.Add(account);
            context.InvestmentInstruments.Add(voo);
            await context.SaveChangesAsync();

            // EUR deposited and fully converted to USD inside Feb 2025; EUR closing = 0, weighted != 0.
            context.InvestmentCashFlows.AddRange(
                new InvestmentCashFlow { AccountId = account.Id, Currency = "EUR", Type = "Deposit", Amount = 1000, Date = start },
                new InvestmentCashFlow { AccountId = account.Id, Currency = "EUR", Type = "Conversion", Amount = -1000, ToCurrency = "USD", ToAmount = 1100, Date = start.AddDays(1) });
            context.InvestmentTransactions.Add(new InvestmentTransaction
            {
                AccountId = account.Id, InstrumentId = voo.Id, Instrument = voo, Type = "Buy",
                TradeDate = start.AddDays(2), Units = 10, UnitPrice = 100, CashAmount = 1000,
            });
            for (var date = start; date <= today; date = date.AddDays(1))
            {
                context.MarketPriceBars.Add(Bar("VOO|", date, 110m));
                context.FxRateBars.Add(new FxRateBar { Provider = ProviderId, BaseCurrency = "USD", QuoteCurrency = "SGD", MarketDate = date, Rate = 1.35m });
            }
            await context.SaveChangesAsync();

            var accounting = new InvestmentAccountingService();
            var provider = new StubProvider();
            var clock = ClockOn(today);
            var snapshots = withSnapshots
                ? new InvestmentSnapshotService(context, accounting, provider, clock, NullLogger<InvestmentSnapshotService>.Instance)
                : null;
            return await new InvestmentPortfolioService(context, accounting, provider, periodSnapshots: snapshots, clock: clock)
                .GetPortfolioAsync("all", CancellationToken.None);
        }

        var cached = await BuildAsync(withSnapshots: true);
        var full = await BuildAsync(withSnapshots: false);

        var febCached = Assert.Single(cached.Chart, point => point.Date == new DateOnly(2025, 2, 28));
        var febFull = Assert.Single(full.Chart, point => point.Date == new DateOnly(2025, 2, 28));
        // 10 * 110 USD holdings + 100 USD cash = 1200 USD * 1.35 = 1620 SGD
        Assert.Equal(1620m, febFull.TotalValue);
        Assert.Equal(febFull.TotalValue, febCached.TotalValue);
    }

    [Fact]
    public void HistorySummarizer_YearAfterIncompleteDecemberIsMarkedIncompleteWithReason()
    {
        var rows = new List<InvestmentPeriodSnapshot>
        {
            new()
            {
                PeriodEnd = new DateOnly(2024, 12, 31), Segment = InvestmentSnapshotSegments.Total,
                OpeningValue = 0, ClosingValue = null, NetContributions = 1000, WeightedContributions = 500,
                IsComplete = false, MissingReason = "No price for ACME on 2024-12-31.",
            },
            new()
            {
                PeriodEnd = new DateOnly(2025, 1, 31), Segment = InvestmentSnapshotSegments.Total,
                OpeningValue = null, ClosingValue = 1200, NetContributions = 0, WeightedContributions = 0,
                IsComplete = true, MissingReason = null,
            },
        };

        var history = InvestmentHistorySummarizer.Summarize("USD", rows);

        var jan = history.Months.Single(month => month.PeriodEnd == new DateOnly(2025, 1, 31));
        Assert.False(jan.IsComplete);
        var y2025 = history.Years.Single(year => year.Year == 2025);
        Assert.False(y2025.IsComplete);
        Assert.NotEmpty(y2025.MissingReasons);
    }

    [Fact]
    public async Task MarketData_WeekendFirstBuyFetchesPrecedingTradingClose()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var voo = new InvestmentInstrument
        {
            Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
        };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(voo);
        await context.SaveChangesAsync();

        var saturday = new DateOnly(2026, 8, 29);
        var friday = new DateOnly(2026, 8, 28);
        var tuesday = new DateOnly(2026, 9, 1);
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id, InstrumentId = voo.Id, Instrument = voo, Type = "Buy",
            TradeDate = saturday, Units = 5, UnitPrice = 100, CashAmount = 500,
        });
        await context.SaveChangesAsync();

        var provider = new WeekendProvider(friday, tuesday);
        var service = new InvestmentMarketDataService(
            context, provider,
            Options.Create(new MarketDataOptions { FreshnessMinutes = 1440 }),
            NullLogger<InvestmentMarketDataService>.Instance,
            clock: ClockOn(new DateOnly(2026, 9, 10)));

        var first = await service.RefreshAsync(CancellationToken.None);
        Assert.False(first.Complete);
        var second = await service.RefreshAsync(CancellationToken.None);
        Assert.True(second.Complete);
        Assert.Contains(context.MarketPriceBars, bar => bar.MarketDate == friday);
    }

    [Fact]
    public async Task SplitRatio_RoundsToStoredPrecisionAndRejectsUnderflowAndOverflow()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var stock = new InvestmentInstrument { Symbol = "SPLT", Name = "Split", Type = "Stock", Currency = "USD", IsCustom = true };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(stock);
        await context.SaveChangesAsync();

        var controller = NewController(context);
        Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, stock.Id, "Buy", new DateOnly(2026, 1, 2), 10, 100, 1000, 0, 0))).Result);

        // Sub-precision SplitFrom rounds to 0 -> 400 BadRequest (not DB constraint 500).
        Assert.IsType<BadRequestObjectResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, stock.Id, "Split", new DateOnly(2026, 2, 1), null, null, null, 0, 0, SplitFrom: 0.00000000004m, SplitTo: 1m))).Result);
        context.ChangeTracker.Clear();

        // Sub-precision 1:1 no-op -> 400 BadRequest.
        Assert.IsType<BadRequestObjectResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, stock.Id, "Split", new DateOnly(2026, 2, 1), null, null, null, 0, 0, SplitFrom: 1.00000000004m, SplitTo: 1.00000000001m))).Result);
        context.ChangeTracker.Clear();

        // Reverse split underflowing units to 0 throws InvestmentValidationException.
        var accounting = new InvestmentAccountingService();
        Assert.Throws<InvestmentValidationException>(() => InvestmentAccountingService.SplitUnits(
            0.0000000001m, new InvestmentTransaction { SplitFrom = 10m, SplitTo = 1m }));

        // Extreme ratio overflowing decimal throws InvestmentValidationException (not OverflowException).
        Assert.Throws<InvestmentValidationException>(() => InvestmentAccountingService.SplitUnits(
            100_000_000m, new InvestmentTransaction { SplitFrom = 0.0000000001m, SplitTo = 1_000_000m }));
    }

    [Fact]
    public async Task Restore_RejectsArchivedAccountOrInstrumentAndNormalizesNonUtcCreatedAt()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var stock = new InvestmentInstrument { Symbol = "VTI", Name = "VTI", Type = "ETF", Currency = "USD", IsCustom = true };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(stock);
        await context.SaveChangesAsync();

        var controller = NewController(context);
        var created = Assert.IsType<InvestmentTransactionDto>(Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, stock.Id, "Buy", new DateOnly(2026, 1, 2), 1, 100, 100, 0, 0))).Result).Value);
        var snapshot = Assert.IsType<DeletedTransactionsSnapshot>(
            Assert.IsType<OkObjectResult>((await controller.DeleteTransaction(created.Id)).Result).Value);

        // Archive the instrument: restore must be refused with Conflict.
        stock.IsArchived = true;
        await context.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await controller.RestoreTransactions(snapshot));

        // Unarchive and pass DateTimeKind.Unspecified CreatedAt: succeeds and stores UTC.
        stock.IsArchived = false;
        await context.SaveChangesAsync();
        var unspecified = snapshot.Transactions[0] with
        {
            CreatedAt = DateTime.SpecifyKind(snapshot.Transactions[0].CreatedAt, DateTimeKind.Unspecified),
        };
        Assert.IsType<NoContentResult>(await controller.RestoreTransactions(new DeletedTransactionsSnapshot([unspecified])));
        Assert.Equal(DateTimeKind.Utc, context.InvestmentTransactions.Single(t => t.Id == created.Id).CreatedAt.Kind);
    }

    [Fact]
    public async Task Restore_UndoesADeleteMadeWhileTheAccountWasAlreadyArchived()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Old broker", BaseCurrency = "USD" };
        var stock = new InvestmentInstrument { Symbol = "VTI", Name = "VTI", Type = "ETF", Currency = "USD", IsCustom = true };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(stock);
        await context.SaveChangesAsync();
        var controller = NewController(context);
        await controller.CreateCashFlow(new CashFlowMutationDto(account.Id, "USD", "Deposit", 100, new DateOnly(2026, 1, 2)));
        await controller.CreateTransaction(new InvestmentTransactionMutationDto(account.Id, stock.Id, "Buy", new DateOnly(2026, 1, 3), 1, 100, 100, 0, 0));
        await controller.CreateTransaction(new InvestmentTransactionMutationDto(account.Id, stock.Id, "Sell", new DateOnly(2026, 1, 4), 1, 100, 100, 0, 0));
        await controller.CreateCashFlow(new CashFlowMutationDto(account.Id, "USD", "Withdrawal", 100, new DateOnly(2026, 1, 5)));
        account.IsArchived = true;
        stock.IsArchived = true;
        await context.SaveChangesAsync();

        // Refusing either Undo would lose a record of an account that was closed correctly.
        var withdrawal = Assert.IsType<InvestmentCashFlowDto>(Assert.IsType<OkObjectResult>(
            (await controller.DeleteCashFlow(context.InvestmentCashFlows.Single(flow => flow.Type == "Withdrawal").Id)).Result).Value);
        var sale = Assert.IsType<DeletedTransactionsSnapshot>(Assert.IsType<OkObjectResult>(
            (await controller.DeleteTransaction(context.InvestmentTransactions.Single(trade => trade.Type == "Sell").Id)).Result).Value);
        Assert.IsType<NoContentResult>(await controller.RestoreTransactions(sale));
        Assert.IsType<NoContentResult>(await controller.RestoreCashFlow(withdrawal));
        Assert.Equal(2, context.InvestmentTransactions.Count());
        Assert.Equal(2, context.InvestmentCashFlows.Count());
    }

    [Fact]
    public async Task RestoreCashFlow_IsRefusedWhenItWouldLeaveMoneyInAnAccountArchivedSince()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        context.InvestmentAccounts.Add(account);
        await context.SaveChangesAsync();
        var controller = NewController(context);
        await controller.CreateCashFlow(new CashFlowMutationDto(account.Id, "USD", "Deposit", 100, new DateOnly(2026, 1, 2)));
        var deposit = Assert.IsType<InvestmentCashFlowDto>(Assert.IsType<OkObjectResult>(
            (await controller.DeleteCashFlow(context.InvestmentCashFlows.Single().Id)).Result).Value);
        account.IsArchived = true;
        await context.SaveChangesAsync();

        Assert.IsType<ConflictObjectResult>(await controller.RestoreCashFlow(deposit));
        await context.SaveChangesAsync();
        Assert.Empty(context.InvestmentCashFlows);
    }

    [Fact]
    public async Task SummaryNetDeposits_NetsOpposingZeroCurrencyBeforeFxLookup()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "SGD" });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "MYR" };
        context.InvestmentAccounts.Add(account);
        await context.SaveChangesAsync();

        var today = new DateOnly(2026, 6, 10);
        context.InvestmentCashFlows.AddRange(
            new InvestmentCashFlow { AccountId = account.Id, Currency = "MYR", Type = "Deposit", Amount = 1000, Date = today.AddDays(-5) },
            new InvestmentCashFlow { AccountId = account.Id, Currency = "MYR", Type = "Withdrawal", Amount = -1000, Date = today.AddDays(-2) });
        await context.SaveChangesAsync();

        var portfolio = await new InvestmentPortfolioService(
                context, new InvestmentAccountingService(), new StubProvider(), clock: ClockOn(today))
            .GetPortfolioAsync("1m", CancellationToken.None);

        Assert.Equal(0m, portfolio.Summary.NetDeposits);
        Assert.Equal(0m, portfolio.Chart[^1].NetDeposits);
    }

    [Fact]
    public async Task CashFlow_RoundsToStoredPrecisionAndRejectsZeroAfterRounding()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        context.InvestmentAccounts.Add(account);
        await context.SaveChangesAsync();

        var controller = NewController(context);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateCashFlow(
            new CashFlowMutationDto(account.Id, "USD", "Deposit", 0.00000000004m, new DateOnly(2026, 1, 5)))).Result);
    }

    [Fact]
    public async Task QueryService_LargePageOffsetReturnsEmptyPageWithoutOverflow()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = new InvestmentQueryService(context);

        var txPage = await service.GetTransactionsAsync(null, null, null, null, null, 100_000_000, 50, CancellationToken.None);
        var cashPage = await service.GetCashFlowsAsync(null, null, null, null, 100_000_000, 50, CancellationToken.None);

        Assert.Empty(txPage.Items);
        Assert.Empty(cashPage.Items);
    }

    [Fact]
    public async Task ProviderId_MixedCasingIsNormalizedOnSaveAndEnforcesHistoricalImmutability()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        context.InvestmentAccounts.Add(account);
        await context.SaveChangesAsync();

        var controller = NewController(context);
        var created = Assert.IsType<InvestmentInstrument>(Assert.IsType<CreatedResult>((await controller.CreateInstrument(
            new InstrumentMutationDto(
                "VOO", "Vanguard S&P 500", "ETF", "USD", null, null, null, null, null, false,
                MarketDataReference: new MarketInstrumentReference("TEST", "VOO|ARCX")))).Result).Value);

        var mapping = context.InvestmentInstrumentMarketMappings.Single(m => m.InvestmentInstrumentId == created.Id);
        Assert.Equal(ProviderId, mapping.ProviderId);

        Assert.IsType<CreatedResult>((await controller.CreateTransaction(
            new InvestmentTransactionMutationDto(account.Id, created.Id, "Buy", new DateOnly(2026, 1, 2), 1, 100, 100, 0, 0))).Result);

        // Changing externalId with differently cased ProviderId must still be refused with Conflict.
        Assert.IsType<ConflictObjectResult>(await controller.UpdateInstrument(
            created.Id,
            new InstrumentMutationDto(
                "VOO", "Vanguard S&P 500", "ETF", "USD", null, null, null, null, null, false,
                MarketDataReference: new MarketInstrumentReference("TeSt", "OTHER|ARCX"))));
    }

    [Fact]
    public async Task TwelveDataProvider_WrapsHttpRequestExceptionAsMarketDataProviderException()
    {
        var handler = new FailingHttpHandler();
        IMarketDataProvider provider = new TwelveDataMarketDataProvider(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.example.test") },
            Options.Create(new TwelveDataMarketDataOptions { ApiKey = "key" }));

        var ex = await Assert.ThrowsAsync<MarketDataProviderException>(() =>
            provider.SearchAsync("VOO", CancellationToken.None));
        Assert.Equal(MarketDataFailure.Provider, ex.Failure);
    }

    [Fact]
    public async Task GetInvestmentsTool_ReturnsAllAccountsForInstrumentCountsAllIncompleteAndSetsTruncated()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD" });
        var a1 = new InvestmentAccount { Name = "IBKR", BaseCurrency = "USD" };
        var a2 = new InvestmentAccount { Name = "Moomoo", BaseCurrency = "USD" };
        context.InvestmentAccounts.AddRange(a1, a2);
        var instruments = Enumerable.Range(1, 11).Select(index => new InvestmentInstrument
        {
            Symbol = $"ETF{index:D2}", Name = $"Fund {index}", Type = "ETF", Currency = "USD",
            ProviderSymbol = $"ETF{index:D2}",
        }).ToList();
        context.InvestmentInstruments.AddRange(instruments);
        await context.SaveChangesAsync();

        var today = new DateOnly(2026, 6, 10);
        // 10 priced holdings + 1 unpriced holding (ETF11) + second account holding for ETF01.
        for (var i = 0; i < 11; i++)
        {
            context.InvestmentTransactions.Add(new InvestmentTransaction
            {
                AccountId = a1.Id, InstrumentId = instruments[i].Id, Instrument = instruments[i], Type = "Buy",
                TradeDate = today.AddDays(-5), Units = 10, UnitPrice = 100, CashAmount = 1000,
            });
            if (i < 10)
                context.MarketPriceBars.Add(Bar($"ETF{i + 1:D2}|", today, 100m + i));
        }
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = a2.Id, InstrumentId = instruments[0].Id, Instrument = instruments[0], Type = "Buy",
            TradeDate = today.AddDays(-3), Units = 5, UnitPrice = 100, CashAmount = 500,
        });
        await context.SaveChangesAsync();

        var tool = new GetInvestmentsTool(new InvestmentPortfolioService(
            context, new InvestmentAccountingService(), new StubProvider(), clock: ClockOn(today)));
        var toolContext = new AiToolContext(false, 1, "USD", today, _ => Task.FromResult(false));

        // Unfiltered: top 10 slice drops unpriced ETF11, yet incompleteHoldings must be 1 and truncated true.
        var allResult = await tool.ExecuteAsync(AiToolArgs.Parse("{}"), toolContext, CancellationToken.None);
        Assert.True(allResult.Truncated);
        using var allDoc = JsonDocument.Parse(JsonSerializer.Serialize(allResult.Data));
        Assert.Equal(1, allDoc.RootElement.GetProperty("coverage").GetProperty("incompleteHoldings").GetInt32());
        Assert.Equal(12, allDoc.RootElement.GetProperty("totalHoldings").GetInt32());

        // Filtered by ETF01: returns BOTH account holdings (IBKR and Moomoo), not truncated.
        var filtered = await tool.ExecuteAsync(
            AiToolArgs.Parse($"{{\"instrumentId\":\"{instruments[0].Id}\"}}"), toolContext, CancellationToken.None);
        Assert.False(filtered.Truncated);
        using var filteredDoc = JsonDocument.Parse(JsonSerializer.Serialize(filtered.Data));
        Assert.Equal(2, filteredDoc.RootElement.GetProperty("holdings").GetArrayLength());
    }

    [Fact]
    public async Task UsualCompletedCycleContribution_IgnoresFutureDatedGrowthTransactions()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var today = new DateOnly(2026, 9, 20);
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 25 });
        context.InvestmentPlans.Add(new InvestmentPlan
        {
            GroupingEnabled = true,
            TargetsEnabled = true,
            GroupsJson = """[{"Key":"USEquity","Label":"US shares","TargetPercentage":100}]""",
            WatchDrift = 3,
            AlertDrift = 5,
        });
        context.CycleBalances.Add(new CycleBalance { Year = 2026, MonthIndex = 7, GrowthContributions = 500m });
        // Future-dated Growth transaction in the upcoming cycle (2026-09-25 -> cycle (2026, 9)).
        context.Transactions.Add(new Transaction
        {
            Id = "future-growth",
            Date = TransactionDate.StartOfDate(new DateOnly(2026, 9, 25)),
            Description = "Planned future deposit",
            Amount = 2000m,
            LedgerCategory = "Growth",
        });
        await context.SaveChangesAsync();

        var service = new InvestmentPortfolioService(
            context, new InvestmentAccountingService(), new StubProvider(),
            allocationService: new InvestmentAllocationService(context, clock: ClockOn(today)),
            clock: ClockOn(today));
        var portfolio = await service.GetPortfolioAsync("1m", CancellationToken.None);

        Assert.NotNull(portfolio.Allocation.ContributionPlan);
        Assert.Equal(1, portfolio.Allocation.ContributionPlan!.CyclesObserved);
        Assert.Equal(500m, portfolio.Allocation.ContributionPlan.RoutineContribution);
    }

    [Fact]
    public void InvestmentScanReview_NegativeDerivedBuyGrossFlagsFiguresDisagree()
    {
        var (figures, checks) = InvestmentScanReview.Reconcile(
            "Buy",
            new InvestmentScanFigures(Units: 2m, UnitPrice: null, Gross: null, Fees: 15m, Taxes: null, Net: 10m));

        Assert.Null(figures.Gross);
        Assert.Contains(InvestmentScanCheck.FiguresDisagree, checks);
    }

    private static MarketPriceBar Bar(string externalId, DateOnly date, decimal close, DateTime? fetchedAt = null) => new()
    {
        Provider = ProviderId, ExternalInstrumentId = externalId, Symbol = externalId.TrimEnd('|'), Mic = "",
        MarketDate = date, Close = close, FetchedAt = fetchedAt ?? DateTime.UtcNow,
    };

    private static FinancialClock ClockOn(DateOnly date) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Financial:TimeZoneId"] = "UTC" }).Build(),
        new FixedTimeProvider(new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)));

    private static InvestmentsController NewController(AppDbContext context)
    {
        var accounting = new InvestmentAccountingService();
        var provider = new StubProvider();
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
            new InvestmentSnapshotService(context, accounting, provider, FinancialClock.Utc, NullLogger<InvestmentSnapshotService>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubProvider : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            ProviderId, "Test", true, MarketDataCapabilities.RequiredForActivation, new MarketDataQuotaPolicy(6, 750, 200));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderPriceBar>>([]);
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderFxBar>>([]);
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic)
            => string.IsNullOrWhiteSpace(symbol) ? null : new(ProviderId, $"{symbol}|{mic}");
    }

    private sealed class WeekendProvider(DateOnly friday, DateOnly tuesday) : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            ProviderId, "Test", true, MarketDataCapabilities.RequiredForActivation, new MarketDataQuotaPolicy(6, 750, 200));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(
            MarketInstrumentReference instrument, DateOnly startDate, DateOnly? endDate, CancellationToken cancellationToken)
        {
            var all = new[]
            {
                new ProviderPriceBar(friday, 99m),
                new ProviderPriceBar(tuesday, 102m),
            };
            return Task.FromResult<IReadOnlyList<ProviderPriceBar>>(
                all.Where(bar => bar.Date >= startDate && (endDate is null || bar.Date <= endDate.Value)).ToList());
        }
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => GetDailySeriesAsync(instrument, startDate, null, cancellationToken);
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderFxBar>>([]);
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic)
            => string.IsNullOrWhiteSpace(symbol) ? null : new(ProviderId, $"{symbol}|{mic}");
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("Network unreachable");
    }
}
