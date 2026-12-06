using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public sealed partial class CategorySuggestionService
{
    // Lifetime usage of one category. The recent sample only shows the model what a category is
    // for; whether it can be removed, and what a merge moves, must come from every record.
    internal sealed record CategoryImpact(int Transactions, int Inflows, int Outflows, int RecurringPayments, bool HasSpendingGuide)
    {
        public static readonly CategoryImpact None = new(0, 0, 0, 0, false);
        public bool InUse => Transactions > 0 || RecurringPayments > 0;
    }

    internal sealed record TransactionImpactRow(string Key, int Count, int Inflows, int Outflows);

    // Separate so a test can compile it against Npgsql: the InMemory provider would accept a
    // grouping PostgreSQL cannot translate.
    internal static IQueryable<TransactionImpactRow> TransactionImpactQuery(IQueryable<Transaction> transactions) =>
        transactions
            .GroupBy(t => t.Category.Trim().ToLower())
            .Select(group => new TransactionImpactRow(
                group.Key,
                group.Count(),
                group.Count(t => t.Amount > 0),
                group.Count(t => t.Amount < 0)));

    private async Task<Dictionary<string, CategoryImpact>> LoadCategoryImpactAsync(
        IEnumerable<TransactionCategory> categories, CancellationToken cancellationToken)
    {
        // Counted the same way the applier moves rows (every transaction, discarded included), so
        // the number shown before a merge is the number that moves.
        var transactions = await TransactionImpactQuery(_context.Transactions.AsNoTracking()).ToListAsync(cancellationToken);
        var recurring = await _context.RecurringPayments
            .AsNoTracking()
            .GroupBy(rp => rp.Category.Trim().ToLower())
            .Select(group => new { Key = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var byTransactions = transactions.ToDictionary(row => row.Key, StringComparer.Ordinal);
        var byRecurring = recurring.ToDictionary(row => row.Key, row => row.Count, StringComparer.Ordinal);
        var impact = new Dictionary<string, CategoryImpact>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in categories)
        {
            var key = category.Name.Trim().ToLowerInvariant();
            byTransactions.TryGetValue(key, out var tx);
            impact[category.Name.Trim()] = new CategoryImpact(
                tx?.Count ?? 0,
                tx?.Inflows ?? 0,
                tx?.Outflows ?? 0,
                byRecurring.GetValueOrDefault(key),
                category.CycleLimit.HasValue);
        }
        return impact;
    }

    /// <summary>
    /// Restates a suggestion against lifetime usage: drops removals of categories still in use and
    /// merges the destination's flow would refuse, and reports what applying it actually moves.
    /// </summary>
    internal static CategoryCleanupSuggestion? WithLifetimeImpact(
        CategoryCleanupSuggestion suggestion,
        IReadOnlyDictionary<string, CategoryImpact> impact,
        IReadOnlyDictionary<string, string> flowByName,
        IReadOnlyCollection<(string Category, decimal Amount)> recent)
    {
        if (suggestion.Type == "add") return suggestion;
        var sources = suggestion.Categories.Select(name => impact.GetValueOrDefault(name, CategoryImpact.None)).ToList();
        var recentCount = recent.Count(t => suggestion.Categories.Contains(t.Category, StringComparer.OrdinalIgnoreCase));
        var transactions = sources.Sum(source => source.Transactions);
        var recurring = sources.Sum(source => source.RecurringPayments);
        var guides = suggestion.Categories
            .Where(name => impact.GetValueOrDefault(name, CategoryImpact.None).HasSpendingGuide)
            .ToList();

        switch (suggestion.Type)
        {
            case "delete":
                // Deletion is refused for a category with any transaction or bill, so recommending
                // it would offer an action the user cannot complete.
                if (sources.Any(source => source.InUse)) return null;
                return suggestion with
                {
                    AffectedTransactionCount = 0,
                    RecentTransactionCount = 0,
                    SpendingGuideCategories = guides,
                };
            case "merge":
                if (suggestion.TargetCategory != null
                    && flowByName.TryGetValue(suggestion.TargetCategory, out var targetFlow)
                    && targetFlow != CategoryFlowType.Both
                    && (targetFlow == CategoryFlowType.Inflow
                        ? sources.Sum(source => source.Outflows) + recurring
                        : sources.Sum(source => source.Inflows)) > 0)
                {
                    return null;
                }
                goto case "consolidate";
            case "consolidate":
                return suggestion with
                {
                    AffectedTransactionCount = transactions,
                    AffectedRecurringPaymentCount = recurring,
                    RecentTransactionCount = recentCount,
                    SpendingGuideCategories = guides,
                };
            case "changeFlow":
                var wrongSide = suggestion.TargetFlow switch
                {
                    CategoryFlowType.Inflow => sources.Sum(source => source.Outflows),
                    CategoryFlowType.Outflow => sources.Sum(source => source.Inflows),
                    _ => 0,
                };
                return suggestion with
                {
                    AffectedTransactionCount = wrongSide,
                    AffectedRecurringPaymentCount = suggestion.TargetFlow == CategoryFlowType.Inflow ? recurring : 0,
                    RecentTransactionCount = recentCount,
                    // A money-in category cannot carry a spending guide, so the change ends it.
                    SpendingGuideCategories = suggestion.TargetFlow == CategoryFlowType.Inflow ? guides : [],
                };
            default:
                return suggestion;
        }
    }
}
