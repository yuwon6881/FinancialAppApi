using FinancialAppApi.Services.Investments;

namespace FinancialAppApi.Tests;

public sealed class InvestmentScanReviewTests
{
    private static InvestmentScanFigures Read(decimal? units = null, decimal? price = null, decimal? gross = null,
        decimal? fees = null, decimal? taxes = null, decimal? net = null) => new(units, price, gross, fees, taxes, net);

    [Fact]
    public void FiguresThatAlreadyAgree_AreLeftAlone()
    {
        var read = Read(10m, 25.5m, 255m, 1m, 0.5m, 256.5m);
        var (figures, checks) = InvestmentScanReview.Reconcile("Buy", read);
        Assert.Equal(read, figures);
        Assert.Empty(checks);
    }

    [Fact]
    public void ATotalReadAsTheGross_IsSplitBackIntoGrossAndTheNamedCharges()
    {
        var (bought, buyChecks) = InvestmentScanReview.Reconcile("Buy", Read(10m, 25.5m, 256.5m, 1m, 0.5m));
        Assert.Equal(255m, bought.Gross);
        Assert.Equal(1m, bought.Fees);
        Assert.Empty(buyChecks);

        var (sold, sellChecks) = InvestmentScanReview.Reconcile("Sell", Read(10m, 25.5m, 253.5m, 1m, 0.5m));
        Assert.Equal(255m, sold.Gross);
        Assert.Empty(sellChecks);
    }

    [Fact]
    public void AChargeTheImageNeverNames_IsWorkedOutFromTheTotalAndReported()
    {
        var (bought, buyChecks) = InvestmentScanReview.Reconcile("Buy", Read(10m, 25.5m, net: 258m));
        Assert.Equal(3m, bought.Fees);
        Assert.Equal([InvestmentScanCheck.FeesWorkedOut], buyChecks);

        // US withholding on a dividend is a tax, not a broker fee.
        var (dividend, dividendChecks) = InvestmentScanReview.Reconcile("Dividend", Read(gross: 100m, net: 70m));
        Assert.Equal(30m, dividend.Taxes);
        Assert.Null(dividend.Fees);
        Assert.Equal([InvestmentScanCheck.TaxesWorkedOut], dividendChecks);
    }

    [Fact]
    public void ARoundedPrice_IsNotADisagreement()
    {
        // 15.2731 units at 65.4712 printed as 65.47.
        var (figures, checks) = InvestmentScanReview.Reconcile("Buy", Read(15.2731m, 65.47m, 999.95m));
        Assert.Equal(65.47m, figures.UnitPrice);
        Assert.Equal(999.95m, figures.Gross);
        Assert.Empty(checks);
    }

    [Theory]
    [InlineData("Buy", 10, 25.5, 520)]
    [InlineData("Buy", 10, 25.5, 200)]
    [InlineData("Sell", 10, 25.5, 300)]
    public void FiguresNothingExplains_KeepTheGrossAndAreReported(string type, decimal units, decimal price, decimal gross)
    {
        var (figures, checks) = InvestmentScanReview.Reconcile(type, Read(units, price, gross));
        Assert.Equal(gross, figures.Gross);
        Assert.Null(figures.UnitPrice);
        Assert.Null(figures.Fees);
        Assert.Equal([InvestmentScanCheck.FiguresDisagree], checks);
    }

    [Fact]
    public void AMissingGross_ComesFromTheTotalAndItsCharges()
    {
        Assert.Equal(100m, InvestmentScanReview.Reconcile("Dividend", Read(taxes: 15m, net: 85m)).Figures.Gross);
        Assert.Equal(100m, InvestmentScanReview.Reconcile("Buy", Read(units: 4m, fees: 2m, net: 102m)).Figures.Gross);
        Assert.Equal(12m, InvestmentScanReview.Reconcile("FeeTax", Read(net: 12m)).Figures.Gross);
        Assert.Equal(7m, InvestmentScanReview.Reconcile("FeeTax", Read(fees: 5m, taxes: 2m)).Figures.Gross);
    }

    [Fact]
    public void APrintedSymbol_FindsOneSavedInvestmentOrNone()
    {
        var voo = Guid.NewGuid(); var berkshire = Guid.NewGuid(); var usd = Guid.NewGuid(); var gbp = Guid.NewGuid();
        var saved = new List<(Guid, string, string)> { (voo, "VOO", "USD"), (berkshire, "BRK.B", "USD"), (usd, "VOD", "USD"), (gbp, "VOD", "GBP") };
        Assert.Equal(voo, InvestmentScanReview.MatchSymbol(" voo ", null, saved));
        Assert.Equal(voo, InvestmentScanReview.MatchSymbol("NYSEARCA:VOO", "USD", saved));
        Assert.Equal(voo, InvestmentScanReview.MatchSymbol("VOO.US", "USD", saved));
        Assert.Equal(berkshire, InvestmentScanReview.MatchSymbol("BRK.B", "USD", saved));
        Assert.Equal(gbp, InvestmentScanReview.MatchSymbol("VOD", "GBP", saved));
        Assert.Null(InvestmentScanReview.MatchSymbol("VOD", null, saved));
        Assert.Null(InvestmentScanReview.MatchSymbol("VT", "USD", saved));
    }
}
