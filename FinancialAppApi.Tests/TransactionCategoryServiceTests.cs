using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace FinancialAppApi.Tests;

public class TransactionCategoryServiceTests
{
    [Fact]
    public async Task GetUsageAsync_GroupsNormalizedNamesAcrossTheInclusiveRangeWithoutAPageLimit()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.Transactions.AddRange(Enumerable.Range(0, 501).Select(index => new Transaction
        {
            Id = $"usage-{index}",
            Date = new DateTime(2026, 7, index % 2 == 0 ? 1 : 31, 12, 0, 0, DateTimeKind.Utc),
            PostedAt = DateTime.UtcNow.AddSeconds(index),
            Description = "Usage",
            Category = index % 2 == 0 ? " Food " : "FOOD",
            LedgerCategory = "Essentials",
            Amount = -1m,
        }));
        context.Transactions.Add(new Transaction
        {
            Id = "discarded-usage",
            Date = new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc),
            PostedAt = DateTime.UtcNow,
            Description = "Discarded",
            Category = "Food",
            LedgerCategory = "Discarded",
        });
        await context.SaveChangesAsync();

        var usage = await NewService(context).GetUsageAsync(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31));

        var result = Assert.Single(usage);
        Assert.Equal("food", result.CategoryKey);
        Assert.Equal(501, result.Count);
    }

    [Fact]
    public async Task GetCategoriesAsync_ReturnsEmptyCollectionWhenThereAreNoCategories()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);

        var categories = await service.GetCategoriesAsync();

        Assert.Empty(categories);
    }

    [Fact]
    public async Task GetCategoriesAsync_ReturnsCategoriesOrderedByName()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "cat-z", Name = "Zed" },
            new TransactionCategory { Id = "cat-a", Name = "Alpha" });
        await context.SaveChangesAsync();

        var service = NewService(context);

        var categories = await service.GetCategoriesAsync();

        Assert.Equal(new[] { "Alpha", "Zed" }, categories.Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task CreateCategoryAsync_CreatesCategoryAndAssignsId()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);
        var category = new TransactionCategory { Name = "Groceries" };

        var result = await service.CreateCategoryAsync(category);

        Assert.Equal(CreateTransactionCategoryStatus.Created, result.Status);
        Assert.StartsWith("cat-", result.Category!.Id);
        Assert.True(await context.TransactionCategories.AnyAsync(c => c.Name == "Groceries"));
    }

    [Fact]
    public async Task CreateCategoryAsync_DedupesReplayOnClientId()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-fixed", Name = "Groceries" });
        await context.SaveChangesAsync();
        var service = NewService(context);

        // Replay of the same offline create (same client id) resolves to the existing row as
        // success rather than a duplicate-name failure for the client's own pending write.
        var result = await service.CreateCategoryAsync(new TransactionCategory { Id = "cat-fixed", Name = "Groceries" });

        Assert.Equal(CreateTransactionCategoryStatus.Existing, result.Status);
        Assert.Equal("cat-fixed", result.Category!.Id);
        Assert.Equal(1, await context.TransactionCategories.CountAsync());
    }

    [Fact]
    public async Task CreateCategoryAsync_RejectsDuplicateName()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-food", Name = "Food" });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.CreateCategoryAsync(new TransactionCategory { Name = "food" });

        Assert.Equal(CreateTransactionCategoryStatus.DuplicateName, result.Status);
        Assert.Equal("Category 'food' already exists.", result.Message);
    }

    [Theory]
    [InlineData("Transfer")]
    [InlineData("Adjustment")]
    public async Task CreateCategoryAsync_RejectsSystemOwnedNames(string name)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);

        var result = await service.CreateCategoryAsync(new TransactionCategory { Name = name });

        Assert.Equal(CreateTransactionCategoryStatus.ReservedName, result.Status);
        Assert.Empty(await context.TransactionCategories.ToListAsync());
    }

    [Theory]
    [InlineData("Transfer")]
    [InlineData("Adjustment")]
    public async Task DeleteCategoryAsync_RejectsSystemOwnedNames(string name)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-system", Name = name });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.DeleteCategoryAsync("cat-system");

        Assert.Equal(DeleteTransactionCategoryStatus.ReservedName, result.Status);
        Assert.True(await context.TransactionCategories.AnyAsync(category => category.Id == "cat-system"));
    }

    [Fact]
    public async Task UpdateCategoryAsync_AllowsInterestCategory()
    {
        // Interest is no longer written by the app, so it is an ordinary category the user owns
        // and may edit like any other.
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-interest", Name = "Interest", Type = CategoryFlowType.Inflow });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.UpdateCategoryAsync("cat-interest", CategoryFlowType.Both, null, updateLimit: false);

        Assert.Equal(UpdateCategoryCycleLimitStatus.Updated, result.Status);
        Assert.Equal(CategoryFlowType.Both, (await context.TransactionCategories.SingleAsync()).Type);
    }

    [Fact]
    public async Task DeleteCategoryAsync_CannotOrphanInterestRows_WithoutAReplacement()
    {
        // Unreserving Interest must not put the posted interest history at risk: a category in
        // use cannot be deleted without naming a replacement every row is moved to.
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-interest", Name = "Interest", Type = CategoryFlowType.Inflow });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-other", Name = "Other" });
        context.Transactions.Add(new Transaction
        {
            Id = "tx-interest",
            Date = new DateTime(2026, 8, 17, 0, 0, 0, DateTimeKind.Utc),
            Description = "Interest earned - RYT",
            Category = "Interest",
            LedgerCategory = "Stability",
            Amount = 0.43m,
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var refused = await service.DeleteCategoryAsync("cat-interest");
        Assert.Equal(DeleteTransactionCategoryStatus.InUse, refused.Status);
        Assert.Equal("Interest", (await context.Transactions.SingleAsync()).Category);

        var reassigned = await service.DeleteCategoryAsync("cat-interest", "cat-other");
        Assert.Equal(DeleteTransactionCategoryStatus.Deleted, reassigned.Status);
        Assert.Equal("Other", (await context.Transactions.SingleAsync()).Category);
    }

    [Fact]
    public async Task DeleteCategoryAsync_DeletesCategory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-food", Name = "Food" });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.DeleteCategoryAsync("cat-food");

        Assert.Equal(DeleteTransactionCategoryStatus.Deleted, result.Status);
        Assert.False(await context.TransactionCategories.AnyAsync(c => c.Id == "cat-food"));
    }

    [Fact]
    public async Task DeleteCategoryAsync_RequiresReplacementWhenCategoryIsInUse()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "cat-food", Name = "Food" },
            new TransactionCategory { Id = "cat-other", Name = "Other" });
        context.Transactions.Add(NewTransaction("tx-1", "Food"));
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.DeleteCategoryAsync("cat-food");

        Assert.Equal(DeleteTransactionCategoryStatus.InUse, result.Status);
        Assert.Equal(1, result.TransactionCount);
        Assert.True(await context.TransactionCategories.AnyAsync(c => c.Id == "cat-food"));
    }

    [Fact]
    public async Task DeleteCategoryAsync_IgnoresSkippedBillsThatNoListShows()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-gym", Name = "Gym" });
        var skipped = NewTransaction("skipped", "Gym");
        skipped.LedgerCategory = "Discarded";
        skipped.Amount = 0m;
        context.Transactions.Add(skipped);
        await context.SaveChangesAsync();

        var result = await NewService(context).DeleteCategoryAsync("cat-gym");

        Assert.Equal(DeleteTransactionCategoryStatus.Deleted, result.Status);
        Assert.Equal("Gym", (await context.Transactions.SingleAsync()).Category);
    }

    [Fact]
    public async Task DeleteCategoryAsync_TransfersTransactionsAndRecurringPaymentsBeforeDelete()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "cat-food", Name = "Food" },
            new TransactionCategory { Id = "cat-other", Name = "Other" });
        context.Transactions.Add(NewTransaction("tx-1", "Food"));
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rec-1",
            Name = "Lunch plan",
            Amount = 50m,
            Frequency = "Monthly",
            Category = "Food",
            LedgerCategory = "Essentials",
            NextDueDate = "2026-07-15",
            DueDate = 15,
            StartDate = "2026-01-01",
            Active = true
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.DeleteCategoryAsync("cat-food", "cat-other");

        Assert.Equal(DeleteTransactionCategoryStatus.Deleted, result.Status);
        Assert.False(await context.TransactionCategories.AnyAsync(c => c.Id == "cat-food"));
        Assert.Equal("Other", (await context.Transactions.SingleAsync()).Category);
        Assert.Equal("Other", (await context.RecurringPayments.SingleAsync()).Category);
    }

    [Fact]
    public async Task UpdateCategoryAsync_UpsertsAnEffectiveDatedGuideAndCanDisableIt()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-transport", Name = "Transport" });
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero));

        var enabled = await service.UpdateCategoryAsync("cat-transport", type: null, cycleLimit: 400m, updateLimit: true);
        var revised = await service.UpdateCategoryAsync("cat-transport", type: null, cycleLimit: 450m, updateLimit: true);

        Assert.Equal(UpdateCategoryCycleLimitStatus.Updated, enabled.Status);
        Assert.Equal(UpdateCategoryCycleLimitStatus.Updated, revised.Status);
        Assert.Equal(450m, (await context.TransactionCategories.SingleAsync()).CycleLimit);
        var guide = await context.CategorySpendingGuides.SingleAsync();
        Assert.Equal("2026-07", guide.EffectiveFromCycleKey);
        Assert.Equal(450m, guide.LimitAmount);

        var disabled = await service.UpdateCategoryAsync("cat-transport", type: null, cycleLimit: null, updateLimit: true);

        Assert.Equal(UpdateCategoryCycleLimitStatus.Updated, disabled.Status);
        Assert.Null((await context.TransactionCategories.SingleAsync()).CycleLimit);
        Assert.Null((await context.CategorySpendingGuides.SingleAsync()).LimitAmount);
    }

    [Fact]
    public async Task UpdateCategoryAsync_RejectsAnInflowCategoryLimit()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "cat-salary",
            Name = "Salary",
            Type = CategoryFlowType.Inflow
        });
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero));

        var result = await service.UpdateCategoryAsync("cat-salary", type: null, cycleLimit: 400m, updateLimit: true);

        Assert.Equal(UpdateCategoryCycleLimitStatus.InvalidAmount, result.Status);
        Assert.Contains("Inflow categories", result.Message);
        Assert.Null((await context.TransactionCategories.SingleAsync()).CycleLimit);
        Assert.Empty(await context.CategorySpendingGuides.ToListAsync());
    }

    [Fact]
    public async Task UpdateCategoryAsync_ChangingToInflowClosesCurrentGuideButPreservesEarlierHistory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "cat-transport",
            Name = "Transport",
            Type = CategoryFlowType.Outflow,
            CycleLimit = 400m
        });
        context.CategorySpendingGuides.AddRange(
            new CategorySpendingGuide
            {
                Id = "guide-old",
                CategoryName = "Transport",
                EffectiveFromCycleKey = "2026-06",
                LimitAmount = 350m
            },
            new CategorySpendingGuide
            {
                Id = "guide-current",
                CategoryName = "Transport",
                EffectiveFromCycleKey = "2026-07",
                LimitAmount = 400m
            });
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero));

        var result = await service.UpdateCategoryAsync(
            "cat-transport",
            CategoryFlowType.Inflow,
            cycleLimit: null,
            updateLimit: false);

        Assert.Equal(UpdateCategoryCycleLimitStatus.Updated, result.Status);
        var category = await context.TransactionCategories.SingleAsync();
        Assert.Equal(CategoryFlowType.Inflow, category.Type);
        Assert.Null(category.CycleLimit);
        var guides = await context.CategorySpendingGuides
            .OrderBy(guide => guide.EffectiveFromCycleKey)
            .ToListAsync();
        Assert.Equal(350m, guides[0].LimitAmount);
        Assert.Null(guides[1].LimitAmount);
    }

    [Fact]
    public async Task DeleteCategoryAsync_ClosesItsGuideWithoutRewritingEarlierCycles()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "cat-transport",
            Name = "Transport",
            CycleLimit = 400m
        });
        context.CategorySpendingGuides.Add(new CategorySpendingGuide
        {
            Id = "guide-old",
            CategoryName = "Transport",
            EffectiveFromCycleKey = "2026-06",
            LimitAmount = 400m
        });
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero));

        var result = await service.DeleteCategoryAsync("cat-transport");

        Assert.Equal(DeleteTransactionCategoryStatus.Deleted, result.Status);
        var guides = await context.CategorySpendingGuides
            .OrderBy(guide => guide.EffectiveFromCycleKey)
            .ToListAsync();
        Assert.Equal(2, guides.Count);
        Assert.Equal(400m, guides[0].LimitAmount);
        Assert.Equal("2026-07", guides[1].EffectiveFromCycleKey);
        Assert.Null(guides[1].LimitAmount);
    }

    private static TransactionCategoryService NewService(
        Database.AppDbContext context,
        DateTimeOffset? utcNow = null)
    {
        var clock = utcNow.HasValue
            ? new FinancialClock(
                TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
                new FixedTimeProvider(utcNow.Value))
            : null;
        return new TransactionCategoryService(context, new MemoryCache(new MemoryCacheOptions()), clock);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static Transaction NewTransaction(string id, string category)
    {
        return new Transaction
        {
            Id = id,
            Date = DateTime.UtcNow,
            Description = "Test transaction",
            Category = category,
            LedgerCategory = "Essentials",
            Amount = -10m
        };
    }

    [Fact]
    public async Task CreateCategoryAsync_RestoringADeletedCategoryReopensItsGuide()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);
        await service.CreateCategoryAsync(new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow, CycleLimit = 150 });
        await service.DeleteCategoryAsync("coffee");

        // Undo of the delete posts the category back with its old limit.
        var restored = await service.CreateCategoryAsync(new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow, CycleLimit = 150 });

        Assert.Equal(CreateTransactionCategoryStatus.Created, restored.Status);
        var guide = await context.CategorySpendingGuides.SingleAsync();
        Assert.Equal(150m, guide.LimitAmount);
    }

    [Fact]
    public async Task CreateCategoryAsync_RefusesALimitOnAMoneyInCategory()
    {
        await using var context = TestHelpers.NewInMemoryContext();

        var result = await NewService(context).CreateCategoryAsync(new TransactionCategory { Name = "Salary", Type = CategoryFlowType.Inflow, CycleLimit = 10 });

        Assert.Equal(CreateTransactionCategoryStatus.InvalidLimit, result.Status);
        Assert.Empty(await context.TransactionCategories.ToListAsync());
    }

    [Fact]
    public async Task DeleteCategoryAsync_RefusesAReplacementWhoseFlowWouldMisfileEntries()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.TransactionCategories.AddRange(
            new TransactionCategory { Id = "coffee", Name = "Coffee", Type = CategoryFlowType.Outflow },
            new TransactionCategory { Id = "salary", Name = "Salary", Type = CategoryFlowType.Inflow });
        context.Transactions.Add(new Transaction { Id = "latte", Description = "Latte", Category = "Coffee", LedgerCategory = "Essentials", Amount = -12, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var result = await NewService(context).DeleteCategoryAsync("coffee", "salary");

        Assert.Equal(DeleteTransactionCategoryStatus.InvalidReplacement, result.Status);
        Assert.Equal("Coffee", (await context.Transactions.SingleAsync()).Category);
    }
}
