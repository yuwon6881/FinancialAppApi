using FinancialAppApi.Contracts;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

/// <summary>The PostgreSQL suite proves the counters behind these; this covers how they are compared.</summary>
public sealed class FinancialFreshnessTests
{
    private static FinancialFreshness At(
        long revision, Dictionary<string, long>? tables = null, string day = "20260710", long market = 500, string build = "abcd1234") =>
        new(revision, tables ?? [], day, market, build);

    [Fact]
    public void ChangedSince_ReportsOnlySlicesThatReadAChangedTable()
    {
        var token = At(7).ToToken("Jul", 2026);

        Assert.Empty(At(7).ChangedSince(token, "Jul", 2026));
        Assert.Equal(
            [RefreshSliceNames.Wishlist],
            At(8, new() { ["WishlistItems"] = 8, ["VaultDocuments"] = 7 }).ChangedSince(token, "Jul", 2026));
        Assert.Contains(
            RefreshSliceNames.Core,
            At(9, new() { ["Transactions"] = 8 }).ChangedSince(token, "Jul", 2026));
    }

    [Fact]
    public void ChangedSince_ReturnsTheCoreForAnotherCycleAndInvestmentsForNewPrices()
    {
        var token = At(7).ToToken("Jul", 2026);

        Assert.Equal([RefreshSliceNames.Core], At(7).ChangedSince(token, "Aug", 2026));
        Assert.Equal([RefreshSliceNames.Core], At(7).ChangedSince(token, "Jul", 2027));
        Assert.Equal([RefreshSliceNames.Investments], At(7, market: 501).ChangedSince(token, "Jul", 2026));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("-7.20260710.500.abcd1234.Jul2026")]
    [InlineData("8.20260710.500.abcd1234.Jul2026")]
    [InlineData("7.20260709.500.abcd1234.Jul2026")]
    [InlineData("7.20260710.500.ffffffff.Jul2026")]
    [InlineData("7.20260710.500.abcd1234.Jul2026.more")]
    public void ChangedSince_ReturnsEverythingWhenTheTokenCannotBeCompared(string token) =>
        Assert.Equal(RefreshSliceNames.All, At(7).ChangedSince(token, "Jul", 2026));

    [Fact]
    public void EverySliceListsTheTablesItReads()
    {
        foreach (var slice in RefreshSliceNames.All) Assert.NotEmpty(RefreshSliceTables.For(slice));
    }
}
