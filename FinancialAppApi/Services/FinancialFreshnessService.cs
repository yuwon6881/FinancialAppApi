using System.Globalization;
using System.Text.Json;
using FinancialAppApi.Contracts;
using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>
/// Tells a client how recent an answer is, so its next refresh can ask for only what moved since.
/// </summary>
/// <remarks>
/// The database counts committed changes per account and per table (see the
/// <c>AddFinancialDataTableRevisions</c> migration). Read it <b>before</b> the data it describes: a
/// change committed in between is then newer than the token and comes back again, never missed.
/// </remarks>
public sealed class FinancialFreshnessService(AppDbContext context, FinancialClock clock)
{
    // A new release can shape or compute an answer differently from the same rows.
    private static readonly string Build =
        typeof(FinancialFreshnessService).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];

    /// <summary>Null when the database keeps no revisions (the in-memory and SQLite test providers).</summary>
    public async Task<FinancialFreshness?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!context.Database.IsNpgsql()) return null;

        var userId = context.RequireCurrentUserId();
        // One statement, so the account's counter and its per-table marks come from one snapshot.
        var row = await context.Database.SqlQuery<FreshnessRow>($$"""
            SELECT
                COALESCE((SELECT "Revision" FROM "FinancialDataRevisions" WHERE "UserId" = {{userId}}), 0) AS "Revision",
                COALESCE((SELECT jsonb_object_agg("TableName", "Revision")::text
                    FROM "FinancialDataTableRevisions" WHERE "UserId" = {{userId}}), '{}') AS "Tables",
                COALESCE((EXTRACT(EPOCH FROM GREATEST(
                    (SELECT MAX("FetchedAt") FROM "MarketPriceBars"),
                    (SELECT MAX("FetchedAt") FROM "FxRateBars"),
                    (SELECT MAX("CheckedAt") FROM "MarketSeriesCoverages"))) * 1000)::bigint, 0) AS "MarketStamp"
            """).SingleAsync(cancellationToken);

        return new FinancialFreshness(
            row.Revision,
            JsonSerializer.Deserialize<Dictionary<string, long>>(row.Tables) ?? [],
            clock.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            row.MarketStamp,
            Build);
    }

    private sealed class FreshnessRow
    {
        public long Revision { get; init; }
        public string Tables { get; init; } = string.Empty;
        public long MarketStamp { get; init; }
    }
}

/// <param name="Revision">The account's committed changes so far.</param>
/// <param name="Tables">The last revision that touched each table; absent means not since tracking began.</param>
/// <param name="Day">The financial day the figures were computed for. Due bills and cycles turn with it.</param>
/// <param name="MarketStamp">When shared prices or rates last moved. They belong to no account, so no revision covers them.</param>
/// <param name="Build">The release that computed the answer.</param>
public sealed record FinancialFreshness(
    long Revision,
    IReadOnlyDictionary<string, long> Tables,
    string Day,
    long MarketStamp,
    string Build)
{
    /// <summary>
    /// The first part is the account's revision, which the web client compares with the one its live
    /// connection reports. The rest is opaque to clients.
    /// </summary>
    public string ToToken(string month, int year) =>
        string.Create(CultureInfo.InvariantCulture, $"{Revision}.{Day}.{MarketStamp}.{Build}.{month}{year}");

    /// <summary>The account's last change to one table.</summary>
    public long RevisionOf(string table) => Tables.GetValueOrDefault(table);

    /// <summary>The slices whose answer may differ from the one <paramref name="since"/> came with.</summary>
    public IReadOnlyList<string> ChangedSince(string since, string month, int year)
    {
        var parts = since.Split('.');
        if (parts.Length != 5
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            // A revision from the future means the database was restored to an earlier point.
            || revision > Revision
            || parts[1] != Day
            || parts[3] != Build)
        {
            return RefreshSliceNames.All;
        }

        var otherPeriod = parts[4] != string.Create(CultureInfo.InvariantCulture, $"{month}{year}");
        var pricesMoved = parts[2] != MarketStamp.ToString(CultureInfo.InvariantCulture);
        return RefreshSliceNames.All
            .Where(slice => slice == RefreshSliceNames.Core && otherPeriod
                || slice == RefreshSliceNames.Investments && pricesMoved
                || RefreshSliceTables.For(slice).Any(table => RevisionOf(table) > revision))
            .ToList();
    }
}

/// <summary>
/// Every account-owned table each slice reads. A table missing here would let a refresh claim that
/// nothing changed, so <c>FreshnessCheck</c> in the PostgreSQL suite compares this list with the SQL
/// each slice really runs.
/// </summary>
public static class RefreshSliceTables
{
    private static readonly IReadOnlyDictionary<string, string[]> Tables = new Dictionary<string, string[]>
    {
        [RefreshSliceNames.Core] =
        [
            "Transactions", "LedgerAccounts", "RecurringPayments", "RecurringPaymentOccurrences", "FinancialSettings",
            "TransactionCategories", "CategorySpendingGuides", "StabilityPlanRevisions", "SavingsGoals", "Loans",
        ],
        [RefreshSliceNames.Recurring] =
        [
            "RecurringPayments", "RecurringPaymentOccurrences", "Transactions", "LedgerAccounts", "Loans",
            "TransactionCategories", "FinancialSettings",
        ],
        [RefreshSliceNames.Categories] = ["TransactionCategories", "CategorySpendingGuides"],
        [RefreshSliceNames.Wishlist] = ["WishlistItems"],
        [RefreshSliceNames.SavingsGoals] = ["SavingsGoals", "SavingsGoalCompletions", "SavingsGoalFundingActions", "Transactions"],
        [RefreshSliceNames.Loans] =
            ["Loans", "LoanRepaymentActions", "RecurringPayments", "RecurringPaymentOccurrences", "Transactions"],
        [RefreshSliceNames.Investments] =
        [
            "InvestmentAccounts", "InvestmentInstruments", "InvestmentInstrumentMarketMappings", "InvestmentPlans",
            "InvestmentTransactions", "InvestmentCashFlows", "FinancialSettings", "Transactions",
        ],
        [RefreshSliceNames.Documents] =
            ["VaultDocuments", "TaxReliefCategoryLimits", "TaxReliefSharedCaps", "TaxReliefEmptyYears"],
    };

    public static IReadOnlyList<string> For(string slice) => Tables[slice];
}
