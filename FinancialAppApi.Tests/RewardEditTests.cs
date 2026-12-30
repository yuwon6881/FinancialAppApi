using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.SavingsGoals;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests;

/// <summary>
/// Editing, focusing, claiming and restoring a reward, on a relational database: the rule that one
/// open reward is in focus lives in an index, which the in-memory provider does not check.
/// </summary>
public sealed class RewardEditTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task TheFocusMovesToAnyReward_OlderOrNewer(int from, int to)
    {
        await using var context = await SeededAsync(focused: from);

        var result = await NewService(context).UpdateWishlistItemAsync(to, Reward(to, focused: true));

        Assert.Equal(WishlistMutationStatus.Success, result.Status);
        Assert.Equal([to], await FocusedAsync(context));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task ClaimingTheRewardInFocus_HandsTheFocusToTheOneLeft(int claimed, int left)
    {
        await using var context = await SeededAsync(focused: claimed);

        var result = await NewService(context).PurchaseWishlistItemAsync(claimed, accountId: TestHelpers.AccountIdFor("Rewards"));

        Assert.Equal(WishlistMutationStatus.Success, result.Status);
        Assert.Equal([left], await FocusedAsync(context));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task DeletingTheRewardInFocus_HandsTheFocusToTheOneLeft(int deleted, int left)
    {
        await using var context = await SeededAsync(focused: deleted);

        var result = await NewService(context).DeleteWishlistItemAsync(deleted);

        Assert.Equal(WishlistMutationStatus.Success, result.Status);
        Assert.Equal($"Reward {deleted}", result.Item!.Name);
        Assert.Equal([left], await FocusedAsync(context));
    }

    [Fact]
    public async Task ARewardClaimedOnAnotherDevice_IsNotDeletedWithItsLedgerEntry()
    {
        await using var context = await SeededAsync(focused: 1);
        await NewService(context).PurchaseWishlistItemAsync(1, transactionId: "claim", accountId: TestHelpers.AccountIdFor("Rewards"));

        var result = await NewService(context).DeleteWishlistItemAsync(1, onlyIfOpen: true);

        Assert.Equal(WishlistMutationStatus.AlreadyPurchased, result.Status);
        Assert.True(await context.Transactions.AnyAsync(entry => entry.Id == "claim"));
        Assert.True(await context.WishlistItems.AnyAsync(item => item.Id == 1));
    }

    [Fact]
    public async Task AddingARewardInFocus_TakesItFromTheOther()
    {
        await using var context = await SeededAsync(focused: 1);
        var added = Reward(0, focused: true);

        var result = await NewService(context).CreateWishlistItemAsync(added);

        Assert.Equal(WishlistMutationStatus.Success, result.Status);
        Assert.Equal([result.Item!.Id], await FocusedAsync(context));
    }

    [Fact]
    public async Task UndoingAFocus_HandsItBackToTheRewardThatHadIt()
    {
        await using var context = await SeededAsync(focused: 1);
        await NewService(context).UpdateWishlistItemAsync(2, Reward(2, focused: true));
        context.ChangeTracker.Clear();

        await NewService(context).UpdateWishlistItemAsync(
            2, Reward(2), seen: Reward(2, focused: true), focusReturnsTo: 1);

        Assert.Equal([1], await FocusedAsync(context));
    }

    [Fact]
    public async Task UndoingAFocus_StaysPutWhenTheEarlierRewardHasBeenClaimed()
    {
        await using var context = await SeededAsync(focused: 1);
        await NewService(context).PurchaseWishlistItemAsync(1, accountId: TestHelpers.AccountIdFor("Rewards"));
        context.ChangeTracker.Clear();

        var result = await NewService(context).UpdateWishlistItemAsync(2, Reward(2), focusReturnsTo: 1);

        Assert.Equal(WishlistMutationStatus.Success, result.Status);
        Assert.Equal([2], await FocusedAsync(context));
    }

    [Fact]
    public async Task AnEdit_LeavesWhatAnotherDeviceChangedMeanwhile()
    {
        await using var context = await SeededAsync(focused: 1);
        // Repriced on the web, and the focus moved, after the phone last looked at reward 1.
        await NewService(context).UpdateWishlistItemAsync(2, Reward(2, focused: true));
        var repriced = Reward(1);
        repriced.Price = 45m;
        await NewService(context).UpdateWishlistItemAsync(1, repriced);
        context.ChangeTracker.Clear();
        var renamed = Reward(1, focused: true);
        renamed.Name = "Headphones";

        await NewService(context).UpdateWishlistItemAsync(1, renamed, seen: Reward(1, focused: true));

        var saved = await context.WishlistItems.AsNoTracking().SingleAsync(item => item.Id == 1);
        Assert.Equal("Headphones", saved.Name);
        Assert.Equal(45m, saved.Price);
        Assert.Equal([2], await FocusedAsync(context));
    }

    [Fact]
    public async Task ARewardAddedBack_KeepsItsPlaceInTheList()
    {
        await using var context = await SeededAsync(focused: 1);
        var added = Reward(0);
        added.CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fromTheFuture = Reward(0);
        fromTheFuture.CreatedAt = DateTime.UtcNow.AddYears(1);

        await NewService(context).CreateWishlistItemAsync(added);
        await NewService(context).CreateWishlistItemAsync(fromTheFuture);

        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), added.CreatedAt);
        Assert.True(fromTheFuture.CreatedAt <= DateTime.UtcNow);
    }

    [Fact]
    public async Task AClaimForAnEarlierDay_IsBoughtThatDayAndPostedNow()
    {
        await using var context = await SeededAsync(focused: 1);
        var postedAt = DateTime.UtcNow;
        var bought = postedAt.Date.AddDays(-3);

        var result = await NewService(context).PurchaseWishlistItemAsync(
            1, bought, transactionId: "claim", postedAt: postedAt, accountId: TestHelpers.AccountIdFor("Rewards"));

        Assert.Equal(postedAt, result.Transaction!.PostedAt);
        Assert.Equal(bought, result.Transaction.Date);
        Assert.Equal(bought, result.Item!.PurchasedAt!.Value.Date);
    }

    [Fact]
    public async Task ANameTooLongToStore_IsRefused()
    {
        await using var context = await SeededAsync(focused: 1);
        var reward = Reward(0);
        reward.Name = new string('x', 201);

        var result = await NewService(context).CreateWishlistItemAsync(reward);

        Assert.Equal(WishlistMutationStatus.NameRequired, result.Status);
    }

    private static async Task<List<int>> FocusedAsync(AppDbContext context) =>
        await context.WishlistItems.AsNoTracking().Where(item => item.IsActive).Select(item => item.Id).ToListAsync();

    private static WishlistItem Reward(int id, bool focused = false) => new()
    {
        Id = id,
        Name = $"Reward {id}",
        Price = 20m,
        IsActive = focused,
    };

    private static WishlistService NewService(AppDbContext context)
    {
        var balances = new CycleBalanceService(context);
        return new WishlistService(context, balances, new SavingsGoalService(context, balances));
    }

    private static async Task<AppDbContext> SeededAsync(int focused)
    {
        var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(TestHelpers.NewSqliteConnection()).Options);
        context.SetCurrentUser(TestHelpers.DefaultUserId);
        context.AppUsers.Add(new AppUser { Id = TestHelpers.DefaultUserId, Username = "test", NormalizedUsername = "TEST", PasswordHash = "x" });
        await context.SaveChangesAsync();
        TestHelpers.SeedLedgerAccounts(context);
        context.Transactions.Add(new Transaction
        {
            Id = "opening",
            Date = DateTime.UtcNow.Date,
            PostedAt = DateTime.UtcNow,
            Description = "Opening balance",
            Category = "Other",
            LedgerCategory = "Rewards",
            Amount = 500m,
            AccountId = TestHelpers.AccountIdFor("Rewards"),
        });
        context.WishlistItems.AddRange(Reward(1, focused == 1), Reward(2, focused == 2));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return context;
    }
}
