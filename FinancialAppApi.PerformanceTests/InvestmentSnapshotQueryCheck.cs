using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Investments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>
/// The stored months ask the database which closes are newer than they are, grouped by month, and the
/// price refresh asks it how fresh each fund is. Both groupings have to run as SQL on PostgreSQL.
/// </summary>
internal static class InvestmentSnapshotQueryCheck
{
    private const string ProviderId = "snapshot-query-check";

    internal static async Task VerifyAsync(AppDbContext context)
    {
        const string userId = "snapshot-query-check";
        context.SetCurrentUser(userId);
        var account = new InvestmentAccount { UserId = userId, Name = "Broker", BaseCurrency = "USD" };
        var fund = new InvestmentInstrument
        {
            UserId = userId, Symbol = "VOO", Name = "S&P 500", Type = "ETF", Currency = "USD", ProviderSymbol = "VOO",
        };
        context.AppUsers.Add(new AppUser { Id = userId, Username = userId, PasswordHash = "performance-only" });
        context.FinancialSettings.Add(new FinancialSetting { UserId = userId, Currency = "USD" });
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(fund);
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            UserId = userId, AccountId = account.Id, InstrumentId = fund.Id, Instrument = fund, Type = "Buy",
            TradeDate = new DateOnly(2026, 1, 5), Units = 10, UnitPrice = 100, CashAmount = 1000,
        });
        context.MarketPriceBars.AddRange(
            Bar(new DateOnly(2026, 1, 30), 105m, DateTime.UtcNow.AddMinutes(-10)),
            Bar(new DateOnly(2026, 2, 27), 110m, DateTime.UtcNow.AddMinutes(-10)));
        await context.SaveChangesAsync();

        var provider = new OfflineProvider();
        var clock = new FinancialClock(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Financial:TimeZoneId"] = "UTC" }).Build(),
            new March2026());
        var snapshots = new InvestmentSnapshotService(
            context, new InvestmentAccountingService(), provider, clock, NullLogger<InvestmentSnapshotService>.Instance);
        var first = (await snapshots.EnsureAsync(CancellationToken.None)).Select(row => row.Id).ToList();

        var march = Bar(new DateOnly(2026, 3, 13), 120m, DateTime.UtcNow.AddMinutes(1));
        context.MarketPriceBars.Add(march);
        await context.SaveChangesAsync();
        var kept = (await snapshots.EnsureAsync(CancellationToken.None)).Select(row => row.Id).ToList();
        if (first.Count == 0 || !first.SequenceEqual(kept))
            throw new InvalidOperationException("A close after the stored months rebuilt them.");

        var february = context.MarketPriceBars.Local.Single(bar => bar.MarketDate == new DateOnly(2026, 2, 27));
        february.Close = 130m;
        february.FetchedAt = DateTime.UtcNow.AddMinutes(1);
        await context.SaveChangesAsync();
        var rebuilt = await snapshots.EnsureAsync(CancellationToken.None);
        if (rebuilt.Single(row => row.PeriodEnd == new DateOnly(2026, 2, 28)
                && row.Segment == InvestmentSnapshotSegments.Total).MarketValue != 1300m)
            throw new InvalidOperationException("A changed close did not rebuild its month.");

        var marketData = new InvestmentMarketDataService(
            context, provider, Options.Create(new MarketDataOptions()),
            NullLogger<InvestmentMarketDataService>.Instance, clock: clock);
        march.FetchedAt = DateTime.UtcNow.AddDays(-2);
        february.FetchedAt = DateTime.UtcNow.AddDays(-2);
        await context.SaveChangesAsync();
        if (!await marketData.AutomaticRefreshRequiredAsync(CancellationToken.None))
            throw new InvalidOperationException("Two-day-old prices were reported as fresh.");
    }

    private static MarketPriceBar Bar(DateOnly date, decimal close, DateTime fetchedAt) => new()
    {
        Provider = ProviderId, ExternalInstrumentId = "VOO|", Symbol = "VOO", Mic = string.Empty,
        MarketDate = date, Close = close, FetchedAt = fetchedAt,
    };

    private sealed class March2026 : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class OfflineProvider : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            ProviderId, "Check", true, MarketDataCapabilities.RequiredForActivation, new MarketDataQuotaPolicy(6, 750, 200));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderPriceBar>>([]);
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderFxBar>>([]);
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic)
            => string.IsNullOrWhiteSpace(symbol) ? null : new(ProviderId, $"{symbol}|{mic}");
    }
}
