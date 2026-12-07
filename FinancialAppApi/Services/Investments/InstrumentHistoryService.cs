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
    DateOnly? FirstBoughtOn,
    // Taken from every stored close in the range, before the series is thinned for drawing: the
    // thinned points can skip the day the price actually peaked or bottomed.
    decimal? LowPrice = null,
    decimal? HighPrice = null);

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
        // Splits in any account: the same split recorded in two brokers adjusts the price once.
        var splits = await context.InvestmentTransactions.AsNoTracking()
            .Where(value => value.InstrumentId == instrumentId && value.Type == "Split" && value.TradeDate <= today)
            .Select(value => new { value.TradeDate, value.SplitFrom, value.SplitTo })
            .Distinct()
            .ToListAsync(cancellationToken);
        var splitRatios = splits.Select(value => new SplitRatio(value.TradeDate, value.SplitFrom ?? 1, value.SplitTo ?? 1)).ToList();
        var (points, low, high) = await LoadPointsAsync(instrument, from, today, splitRatios, cancellationToken);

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
            transactions.FirstOrDefault(value => value.Type == "Buy")?.TradeDate,
            low,
            high);
    }

    private async Task<(IReadOnlyList<InstrumentHistoryPointDto> Points, decimal? Low, decimal? High)> LoadPointsAsync(
        InvestmentInstrument instrument,
        DateOnly? from,
        DateOnly today,
        IReadOnlyList<SplitRatio> splits,
        CancellationToken cancellationToken)
    {
        if (instrument.IsCustom) return ([], null, null);
        var reference = await MarketDataReferenceResolver.ResolveAsync(
            context, instrument, provider, cancellationToken);
        if (reference is null) return ([], null, null);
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
            .Select(value => new InstrumentHistoryPointDto(value.MarketDate, value.Close * SplitFactorAfter(value.MarketDate, splits)))
            .ToList();
        return (
            InvestmentChartRange.SampleByDate(points, point => point.Date),
            points.Count > 0 ? points.Min(point => point.Price) : null,
            points.Count > 0 ? points.Max(point => point.Price) : null);
    }

    private sealed record SplitRatio(DateOnly Date, decimal From, decimal To);

    /// <summary>
    /// Stored closes are as traded, so a split shows as a cliff. The fund's own chart reads in
    /// today's units instead: each close is scaled by every split after it, which keeps it
    /// comparable with the average price paid, already in post-split units.
    /// </summary>
    private static decimal SplitFactorAfter(DateOnly date, IReadOnlyList<SplitRatio> splits)
    {
        var factor = 1m;
        foreach (var split in splits)
        {
            if (split.Date > date && split.To > 0) factor = factor * split.From / split.To;
        }
        return factor;
    }
}
