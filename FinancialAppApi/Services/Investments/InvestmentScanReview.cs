namespace FinancialAppApi.Services.Investments;

/// <summary>The figures read off one trade, dividend or charge. Null is "not shown", never zero.</summary>
public sealed record InvestmentScanFigures(
    decimal? Units,
    decimal? UnitPrice,
    decimal? Gross,
    decimal? Fees,
    decimal? Taxes,
    // What actually left or reached the broker cash: gross plus charges on a buy, less charges otherwise.
    decimal? Net);

/// <summary>What the reviewer should look at before saving, as codes the app words for itself.</summary>
public static class InvestmentScanCheck
{
    public const string FeesWorkedOut = "feesWorkedOut";
    public const string TaxesWorkedOut = "taxesWorkedOut";
    public const string FiguresDisagree = "figuresDisagree";
    public const string CurrencyDiffers = "currencyDiffers";
    public const string DateUnclear = "dateUnclear";
    public const string SeveralActivities = "severalActivities";
}

/// <summary>
/// Turns figures read off an image into ones that can be saved together. Brokers print the total
/// where the gross is expected, round the price, or show the total without naming the charge, so
/// each reading is tested against the others: what the arithmetic settles is settled, and whatever
/// it cannot settle is reported instead of being quietly picked.
/// </summary>
public static class InvestmentScanReview
{
    // Largest share of the gross that is believable as charges nobody named: dearer than any
    // retail commission, and just above the 30% US dividend withholding.
    private const decimal MaxUnnamedFee = 0.10m;
    private const decimal MaxUnnamedDividendTax = 0.35m;

    public static (InvestmentScanFigures Figures, IReadOnlyList<string> Checks) Reconcile(
        string? type, InvestmentScanFigures read)
    {
        if (type == "FeeTax")
        {
            var charge = (read.Fees ?? 0) + (read.Taxes ?? 0);
            return (read with { Gross = read.Gross ?? (charge > 0 ? charge : read.Net), Fees = null, Taxes = null, Net = null }, []);
        }
        if (type is not ("Buy" or "Sell" or "Dividend")) return (read, []);

        var checks = new List<string>();
        var (_, _, gross, fees, taxes, net) = read;
        var unitPrice = read.UnitPrice;
        var direction = type == "Buy" ? 1 : -1;
        var isTrade = type != "Dividend";

        if (isTrade && gross is { } shown && read.Units is { } units && unitPrice is { } price)
        {
            var product = units * price;
            var tolerance = 0.01m + RoundingSlack(units, price) + RoundingSlack(price, units);
            var gap = (shown - product) * direction;
            if (Math.Abs(gap) > tolerance)
            {
                var named = (fees ?? 0) + (taxes ?? 0);
                var isTotal = named > 0
                    ? Math.Abs(gap - named) <= tolerance
                    : fees is null && taxes is null && gap > 0 && gap <= product * MaxUnnamedFee;
                if (isTotal)
                {
                    net ??= shown;
                    gross = decimal.Round(product, 2, MidpointRounding.AwayFromZero);
                }
                else
                {
                    // The gross is what cost and cash are built from, so it stays and the price gives way.
                    unitPrice = null;
                    checks.Add(InvestmentScanCheck.FiguresDisagree);
                }
            }
        }

        if (gross is null && net is { } total && !(isTrade && read.Units is not null && unitPrice is not null))
        {
            gross = total - direction * ((fees ?? 0) + (taxes ?? 0));
            if (gross <= 0)
            {
                gross = null;
                checks.Add(InvestmentScanCheck.FiguresDisagree);
            }
        }

        var known = gross ?? (isTrade && read.Units is { } held && unitPrice is { } each ? held * each : null);
        if (known is { } amount && net is { } settled && !checks.Contains(InvestmentScanCheck.FiguresDisagree))
        {
            var unnamed = (settled - amount) * direction - (fees ?? 0) - (taxes ?? 0);
            var limit = amount * (isTrade ? MaxUnnamedFee : MaxUnnamedDividendTax);
            if (Math.Abs(unnamed) > 0.05m)
            {
                var canBeTax = taxes is null && (!isTrade || fees is not null);
                var canBeFee = fees is null && !canBeTax;
                if (unnamed > 0 && unnamed <= limit && (canBeTax || canBeFee))
                {
                    if (canBeTax) taxes = unnamed; else fees = unnamed;
                    checks.Add(canBeTax ? InvestmentScanCheck.TaxesWorkedOut : InvestmentScanCheck.FeesWorkedOut);
                }
                else checks.Add(InvestmentScanCheck.FiguresDisagree);
            }
        }

        return (new InvestmentScanFigures(read.Units, unitPrice, gross > 0 ? gross : null, fees, taxes, net), checks);
    }

    /// <summary>
    /// The saved investment a printed symbol names. Brokers decorate it (NASDAQ:VOO, VOO.US, 5347.KL),
    /// so the bare code counts too, but only when it names exactly one saved investment.
    /// </summary>
    public static Guid? MatchSymbol(
        string? printed, string? currency, IReadOnlyList<(Guid Id, string Symbol, string Currency)> saved)
    {
        if (string.IsNullOrWhiteSpace(printed)) return null;
        var full = printed.Trim().ToUpperInvariant();
        var withoutMarket = full[(full.LastIndexOf(':') + 1)..].Trim();
        var dot = withoutMarket.LastIndexOf('.');
        // One letter after the dot is a share class (BRK.B), not a market.
        var bare = dot > 0 && withoutMarket.Length - dot > 2 ? withoutMarket[..dot] : withoutMarket;
        foreach (var code in new[] { full, withoutMarket, bare }.Distinct())
        {
            var matches = saved.Where(value => value.Symbol.Equals(code, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1)
                matches = matches.Where(value => value.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) return matches[0].Id;
        }
        return null;
    }

    // A figure printed to two decimals may stand for anything half a cent either way, and that is
    // multiplied by the other figure. A whole number is taken as exact.
    private static decimal RoundingSlack(decimal multiplier, decimal printed)
        => printed.Scale == 0 ? 0 : multiplier * 0.5m / (decimal)Math.Pow(10, Math.Min((int)printed.Scale, 10));
}
