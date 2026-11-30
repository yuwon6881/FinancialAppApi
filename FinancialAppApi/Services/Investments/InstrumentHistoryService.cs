using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Investments;

public sealed record InstrumentHistoryPointDto(DateOnly Date, decimal Price);

public sealed record InstrumentHistoryDto(
    Guid InstrumentId,
    string Symbol,
    string Name,
    string Currency,
    IReadOnlyList<InstrumentHistoryPointDto> Points,
    decimal? AverageCostNative,
    decimal? LatestPriceNative,
    decimal Units,
    DateOnly? FirstBoughtOn);

/// <summary>
/// The price history of a single fund, for the detail view behind a holding row.
/// Reads only stored price bars — it never calls the market-data provider, whose
/// quota is shared across every user.
/// </summary>
public sealed class InstrumentHistoryService(
    AppDbContext context,
    InvestmentAccountingService accounting,
    IMarketDataProvider provider,
    FinancialClock? clock = null)
{
    public async Task<InstrumentHistoryDto?> GetAsync(
        Guid instrumentId,
        string range,
        CancellationToken cancellationToken,
        Guid? accountId = null)
    {
        var instrument = await context.InvestmentInstruments.AsNoTracking()
            .FirstOrDefaultAsync(value => value.Id == instrumentId, cancellationToken);
        if (instrument is null) return null;

        var today = (clock ?? FinancialClock.Utc).Today;
        var transactions = await context.InvestmentTransactions.AsNoTracking()
            .Include(value => value.Instrument)
            .Where(value => value.InstrumentId == instrumentId && value.TradeDate <= today &&
                            (accountId == null || value.AccountId == accountId))
            .OrderBy(value => value.TradeDate)
            .ToListAsync(cancellationToken);

        var from = InvestmentChartRange.StartFor(range, today);
        var points = await LoadPointsAsync(instrument, from, today, cancellationToken);

        var positions = accounting
            .Calculate(transactions)
            .Positions
            .Where(value => value.InstrumentId == instrumentId)
            .ToList();
        var units = positions.Sum(value => value.Units);
        var costBasis = positions.Sum(value => value.CostBasisNative);

        return new InstrumentHistoryDto(
            instrument.Id,
            instrument.Symbol,
            instrument.Name,
            instrument.Currency,
            points,
            units > 0 ? costBasis / units : null,
            points.Count > 0 ? points[^1].Price : null,
            units,
            transactions.FirstOrDefault(value => value.Type == "Buy")?.TradeDate);
    }

    private async Task<IReadOnlyList<InstrumentHistoryPointDto>> LoadPointsAsync(
        InvestmentInstrument instrument,
        DateOnly? from,
        DateOnly today,
        CancellationToken cancellationToken,
        Guid? accountId = null)
    {
        if (instrument.IsCustom) return [];
        var reference = await MarketDataReferenceResolver.ResolveAsync(
            context, instrument, provider, cancellationToken);
        if (reference is null) return [];
        var bars = await context.MarketPriceBars.AsNoTracking()
            .Where(value => value.Provider == provider.Descriptor.Id &&
                            value.ExternalInstrumentId == reference.ExternalId &&
                            value.MarketDate <= today &&
                            (from == null || value.MarketDate >= from))
            .ToListAsync(cancellationToken);

        var points = bars
            .GroupBy(value => value.MarketDate)
            .Select(group => group.OrderByDescending(value => value.FetchedAt).First())
            .OrderBy(value => value.MarketDate)
            .Select(value => new InstrumentHistoryPointDto(value.MarketDate, value.Close))
            .ToList();
        return InvestmentChartRange.Sample(points);
    }
}
