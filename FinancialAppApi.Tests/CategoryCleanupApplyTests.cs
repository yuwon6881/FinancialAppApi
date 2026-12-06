using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public class CategoryCleanupApplyTests
{
    private static CategorySuggestionService NewService(AppDbContext context, IMemoryCache cache) => new(
        new AiClient(new HttpClient(), TestHelpers.NewConfiguration(), NullLogger<AiClient>.Instance),
        context,
        new TransactionCategoryService(context, cache),
        cache,
        new CategoryCleanupApplier(context));

    private static Transaction Tx(string id, string category, decimal amount, DateTime? date = null) => new()
    {
        Id = id, Description = id, Category = category, LedgerCategory = "Essentials",
        Amount = amount, Date = date ?? DateTime.UtcNow,
    };

    private static RecurringPayment Bill(string id, string category) => new()
    {
        Id = id, Name = id, Category = category, LedgerCategory = "Essentials", Frequency = "Monthly",
        Amount = 50, StartDate = "2026-01-01", Active = true,
    };

    private static async Task<CategoryCleanupApplyResult> Apply(CategorySuggestionService service, params CategoryCleanupAction[] actions)
    {
        var outcome = await service.ApplyCategoryCleanupAsync(actions);
        Assert.Null(outcome.ConflictMessage);
        return outcome.Result!;
    }

    [Fact]
    public async Task UndoMerge_LeavesEntriesReclassifiedAfterTheMerge()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow },
            new TransactionCategory { Id = "dining", Name = "Dining", Type = CategoryFlowType.Outflow },
            new TransactionCategory { Id = "business", Name = "Business", Type = CategoryFlowType.Outflow });
        context.Transactions.AddRange(Tx("latte", "Coffee", -12), Tx("beans", "Coffee", -40));
        context.RecurringPayments.Add(Bill("club", "Coffee"));
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = NewService(context, cache);

        var merge = await Apply(service, new CategoryCleanupAction("merge", ["Coffee"], "Dining"));
        // A correction made after the merge must survive its Undo.
        (await context.Transactions.SingleAsync(t => t.Id == "beans")).Category = "Business";
        await context.SaveChangesAsync();
        await Apply(service, [.. merge.UndoActions]);

        context.ChangeTracker.Clear();
        Assert.Equal("Coffee", (await context.Transactions.SingleAsync(t => t.Id == "latte")).Category);
        Assert.Equal("Business", (await context.Transactions.SingleAsync(t => t.Id == "beans")).Category);
        Assert.Equal("Coffee", (await context.RecurringPayments.SingleAsync(rp => rp.Id == "club")).Category);
        Assert.True(await context.TransactionCategories.AnyAsync(c => c.Name == "Coffee"));
    }

    [Fact]
    public async Task UndoMerge_OfSevenCategories_RestoresEverySource()
    {
        // Seven sources produce 21 undo steps; the old 20-action cap dropped the last one.
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "target", Name = "Target" });
        var sources = Enumerable.Range(1, 7).Select(index => $"Source {index}").ToList();
        foreach (var name in sources)
        {
            context.TransactionCategories.Add(new TransactionCategory { Id = name, Name = name });
            context.Transactions.Add(Tx($"tx-{name}", name, -10));
            context.RecurringPayments.Add(Bill($"rp-{name}", name));
        }
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = NewService(context, cache);

        var merge = await Apply(service, new CategoryCleanupAction("merge", sources, "Target"));
        Assert.Equal(21, merge.UndoActions.Count);
        await Apply(service, [.. merge.UndoActions]);

        context.ChangeTracker.Clear();
        foreach (var name in sources)
        {
            Assert.Equal(name, (await context.Transactions.SingleAsync(t => t.Id == $"tx-{name}")).Category);
            Assert.Equal(name, (await context.RecurringPayments.SingleAsync(rp => rp.Id == $"rp-{name}")).Category);
        }
    }

    [Fact]
    public async Task Apply_RefusesRequestsItCannotRunInFullInsteadOfTrimmingThem()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "target", Name = "Target" });
        var sources = Enumerable.Range(1, CategoryCleanupApplier.MaxCategoriesPerAction + 1).Select(index => $"Source {index}").ToList();
        foreach (var name in sources) context.TransactionCategories.Add(new TransactionCategory { Id = name, Name = name });
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = NewService(context, cache);

        var tooManySources = await service.ApplyCategoryCleanupAsync([new CategoryCleanupAction("merge", sources, "Target")]);
        var tooManyActions = await service.ApplyCategoryCleanupAsync(
            Enumerable.Range(0, CategorySuggestionService.MaxCleanupActions + 1).Select(_ => new CategoryCleanupAction("delete", ["Source 1"])).ToList());

        Assert.NotNull(tooManySources.ConflictMessage);
        Assert.NotNull(tooManyActions.ConflictMessage);
        context.ChangeTracker.Clear();
        Assert.Equal(sources.Count + 1, await context.TransactionCategories.CountAsync());
    }

    [Fact]
    public async Task Merge_RefusesMovingMoneyOutIntoAMoneyInCategory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow },
            new TransactionCategory { Id = "salary", Name = "Salary", Type = CategoryFlowType.Inflow });
        context.Transactions.Add(Tx("latte", "Coffee", -12));
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = NewService(context, cache);

        var outcome = await service.ApplyCategoryCleanupAsync([new CategoryCleanupAction("merge", ["Coffee"], "Salary")]);

        Assert.Contains("money-out", outcome.ConflictMessage);
        context.ChangeTracker.Clear();
        Assert.Equal("Coffee", (await context.Transactions.SingleAsync()).Category);
    }

    [Fact]
    public async Task Review_DoesNotOfferToDeleteACategoryWithOnlyOldEntriesBillsOrALimit()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "old", Name = "Old" },
            new TransactionCategory { Id = "billed", Name = "Billed" },
            new TransactionCategory { Id = "limited", Name = "Limited", CycleLimit = 150 },
            new TransactionCategory { Id = "busy", Name = "Busy" },
            new TransactionCategory { Id = "unused", Name = "Unused" });
        // 1,000 newer entries push Old's only entries out of the review's recent sample.
        context.Transactions.AddRange(Enumerable.Range(0, 1000).Select(index => Tx($"busy-{index}", "Busy", -1, DateTime.UtcNow.AddMinutes(-index))));
        context.Transactions.AddRange(Enumerable.Range(0, 3).Select(index => Tx($"old-{index}", "Old", -5, DateTime.UtcNow.AddYears(-8))));
        context.RecurringPayments.Add(Bill("insurance", "Billed"));
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var review = (await NewService(context, cache).ReviewCategoryCleanupAsync()).Data!;

        var delete = Assert.Single(review.Suggestions, s => s.Type == "delete");
        Assert.Equal(["Unused"], delete.Categories);
    }

    [Fact]
    public async Task Review_ReportsEverythingAConsolidationWouldMove()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "busy", Name = "Busy" },
            new TransactionCategory { Id = "coffee", Name = "Coffee", CycleLimit = 150 });
        context.Transactions.AddRange(Tx("coffee-new-1", "Coffee", -4), Tx("coffee-new-2", "Coffee", -4));
        context.Transactions.AddRange(Enumerable.Range(0, 1000).Select(index => Tx($"busy-{index}", "Busy", -1, DateTime.UtcNow.AddMinutes(-index - 1))));
        context.Transactions.AddRange(Enumerable.Range(0, 400).Select(index => Tx($"coffee-old-{index}", "Coffee", -4, DateTime.UtcNow.AddYears(-5))));
        context.RecurringPayments.AddRange(Bill("beans-1", "Coffee"), Bill("beans-2", "Coffee"), Bill("beans-3", "Coffee"));
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var review = (await NewService(context, cache).ReviewCategoryCleanupAsync()).Data!;

        var consolidate = Assert.Single(review.Suggestions, s => s.Type == "consolidate");
        Assert.Equal(2, consolidate.RecentTransactionCount);
        Assert.Equal(402, consolidate.AffectedTransactionCount);
        Assert.Equal(3, consolidate.AffectedRecurringPaymentCount);
        Assert.Equal(["Coffee"], consolidate.SpendingGuideCategories);
    }

    [Fact]
    public async Task Merge_RestatesPastLimitsTogetherAndUndoPutsThemBack()
    {
        // January: Coffee RM150 (spent 120), Dining RM500 (spent 450). After the merge January's
        // entries all read as Dining, so Dining's January limit must be RM650, not RM500.
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow, CycleLimit = 150 },
            new TransactionCategory { Id = "dining", Name = "Dining", Type = CategoryFlowType.Outflow, CycleLimit = 500 });
        context.CategorySpendingGuides.AddRange(
            new CategorySpendingGuide { Id = "g-coffee", CategoryName = "Coffee", EffectiveFromCycleKey = "2020-01", LimitAmount = 150 },
            new CategorySpendingGuide { Id = "g-dining", CategoryName = "Dining", EffectiveFromCycleKey = "2020-01", LimitAmount = 500 });
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = NewService(context, cache);

        var merge = await Apply(service, new CategoryCleanupAction("merge", ["Coffee"], "Dining"));

        context.ChangeTracker.Clear();
        var guides = await context.CategorySpendingGuides.ToListAsync();
        Assert.Equal(650m, guides.Single(g => g.CategoryName == "Dining" && g.EffectiveFromCycleKey == "2020-01").LimitAmount);
        Assert.DoesNotContain(guides, g => g.CategoryName == "Coffee" && g.EffectiveFromCycleKey == "2020-01");
        // Today's Dining limit is unchanged by restating the past.
        var current = guides.Where(g => g.CategoryName == "Dining").MaxBy(g => g.EffectiveFromCycleKey)!;
        Assert.Equal(500m, current.LimitAmount);

        await Apply(service, [.. merge.UndoActions]);

        context.ChangeTracker.Clear();
        guides = await context.CategorySpendingGuides.ToListAsync();
        Assert.Equal(500m, guides.Single(g => g.Id == "g-dining").LimitAmount);
        Assert.Equal(150m, guides.Single(g => g.Id == "g-coffee").LimitAmount);
    }

    [Fact]
    public async Task Merge_LeavesACycleUntrackedWhenOnlyOneSideHadALimit()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow },
            new TransactionCategory { Id = "dining", Name = "Dining", Type = CategoryFlowType.Outflow });
        context.CategorySpendingGuides.Add(new CategorySpendingGuide { Id = "g-coffee", CategoryName = "Coffee", EffectiveFromCycleKey = "2020-01", LimitAmount = 150 });
        await context.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await Apply(NewService(context, cache), new CategoryCleanupAction("merge", ["Coffee"], "Dining"));

        context.ChangeTracker.Clear();
        // Dining's untracked spending now shares January, so RM150 would describe nothing real.
        Assert.All(await context.CategorySpendingGuides.Where(g => g.CategoryName == "Dining").ToListAsync(), g => Assert.Null(g.LimitAmount));
    }

    [Fact]
    public void ImpactQuery_TranslatesForPostgres()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only;Username=none;Password=none")
            .Options;
        using var context = new AppDbContext(options);
        context.SetCurrentUser(TestHelpers.DefaultUserId);

        var sql = CategorySuggestionService.TransactionImpactQuery(context.Transactions.AsNoTracking()).ToQueryString();

        Assert.Contains("GROUP BY", sql);
    }
}
