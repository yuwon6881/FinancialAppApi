using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Investments;

/// <summary>
/// Scales stored as-traded closes into post-split units whenever a valuation or daily-change
/// comparison crosses a split date. Cross-account splits on the same date with equivalent ratios
/// (for example 1:2 in one broker and 2:4 in another) are counted once.
/// </summary>
internal static class InvestmentSplitPriceAdjuster
{
    internal readonly record struct SplitEvent(DateOnly Date, decimal From, decimal To);

    public static IReadOnlyList<SplitEvent> Deduplicate(
        IEnumerable<(DateOnly Date, decimal? From, decimal? To)> splits)
    {
        var unique = new List<SplitEvent>();
        foreach (var (date, from, to) in splits.OrderBy(value => value.Date))
        {
            if (from is not > 0 || to is not > 0) continue;
            var candidate = new SplitEvent(date, from.Value, to.Value);
            if (!unique.Any(existing => existing.Date == candidate.Date && SameRatio(existing, candidate)))
                unique.Add(candidate);
        }
        return unique;
    }

    public static Dictionary<Guid, IReadOnlyList<SplitEvent>> GroupByInstrument(
        IEnumerable<InvestmentTransaction> transactions)
        => transactions
            .Where(value => value.Type == "Split" && value.SplitFrom is > 0 && value.SplitTo is > 0)
            .GroupBy(value => value.InstrumentId)
            .ToDictionary(
                group => group.Key,
                group => Deduplicate(group.Select(value => (value.TradeDate, value.SplitFrom, value.SplitTo))));

    /// <summary>
    /// Converts a close recorded on <paramref name="barDate"/> into the unit basis held on
    /// <paramref name="valuationDate"/> by applying every split in (barDate, valuationDate].
    /// </summary>
    public static decimal FactorBetween(
        DateOnly barDate,
        DateOnly valuationDate,
        IReadOnlyList<SplitEvent>? splits)
    {
        if (splits is null || splits.Count == 0 || barDate >= valuationDate) return 1m;
        var factor = 1m;
        foreach (var split in splits)
        {
            if (split.Date > barDate && split.Date <= valuationDate && split.To > 0)
                factor = factor * split.From / split.To;
        }
        return factor;
    }

    public static decimal Adjust(
        decimal price,
        DateOnly barDate,
        DateOnly valuationDate,
        IReadOnlyList<SplitEvent>? splits)
        => price * FactorBetween(barDate, valuationDate, splits);

    private static bool SameRatio(SplitEvent left, SplitEvent right)
    {
        try
        {
            return left.From * right.To == left.To * right.From;
        }
        catch (OverflowException)
        {
            return left.From / left.To == right.From / right.To;
        }
    }
}
