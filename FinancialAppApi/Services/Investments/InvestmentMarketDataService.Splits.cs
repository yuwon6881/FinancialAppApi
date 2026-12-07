using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Investments;

public sealed partial class InvestmentMarketDataService
{
    /// <summary>
    /// Keeps an instrument's stored closes as traded once a split is on record.
    /// </summary>
    /// <remarks>
    /// Valuation multiplies the units held on a date by that date's close, and a split changes the
    /// units on its date, so the closes must be the prices actually traded. The provider is asked
    /// for those now, but bars it returned earlier came split-adjusted: a close before the split,
    /// fetched after it, may already be divided by the ratio. A close fetched before the split
    /// happened cannot have been adjusted for it, and one on or after the split date is the same
    /// either way, so only the bars in between are dropped. The series' coverage then moves up to
    /// the split date, which makes the next refresh fetch that history again. Bars are shared by
    /// every user, so this corrects them for everyone holding the instrument. Changes are staged on
    /// the context and saved with the split itself.
    /// </remarks>
    public async Task ReconcileSplitPricesAsync(
        InvestmentInstrument instrument,
        DateOnly splitDate,
        CancellationToken cancellationToken)
    {
        if (instrument.IsCustom) return;
        var reference = await MarketDataReferenceResolver.ResolveAsync(context, instrument, provider, cancellationToken);
        if (reference is null) return;
        var splitStart = splitDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var possiblyAdjusted = await context.MarketPriceBars
            .Where(value => value.Provider == ProviderId &&
                            value.ExternalInstrumentId == reference.ExternalId &&
                            value.MarketDate < splitDate &&
                            value.FetchedAt >= splitStart)
            .ToListAsync(cancellationToken);
        if (possiblyAdjusted.Count == 0) return;

        context.MarketPriceBars.RemoveRange(possiblyAdjusted);
        var coverage = await LoadCoverageAsync(MarketSeriesKinds.Price, reference.ExternalId, cancellationToken);
        if (coverage is null)
        {
            context.MarketSeriesCoverages.Add(new MarketSeriesCoverage
            {
                Provider = ProviderId,
                Kind = MarketSeriesKinds.Price,
                SeriesKey = reference.ExternalId,
                CoveredFrom = splitDate,
                CheckedAt = _clock.UtcNow,
            });
        }
        else if (coverage.CoveredFrom < splitDate)
        {
            coverage.CoveredFrom = splitDate;
        }
    }
}
