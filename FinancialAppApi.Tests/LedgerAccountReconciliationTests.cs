using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace FinancialAppApi.Tests;

public sealed class LedgerAccountReconciliationTests
{
    private static LedgerAccountService Service(AppDbContext context) => new(
        context,
        new LedgerAccountBalanceService(context),
        new CycleBalanceService(context));

    [Fact]
    public async Task ReconcileRejectsMalformedTargetInsteadOfInterpretingItAsZero()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var controller = new LedgerAccountsController(Service(context))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var dto = JsonSerializer.Deserialize<LedgerAccountReconcileDto>("""
            {"OperationId":"op-test","Bucket":"Essentials","ExpectedBucketTotal":0,
             "Targets":[{"Id":"acct-main","Name":"Cash","ExpectedCurrent":0,"Target":"invalid amount"}]}
            """)!;

        Assert.IsType<BadRequestObjectResult>(await controller.Reconcile(dto));
        Assert.Empty(context.Transactions);
    }

    [Fact]
    public async Task ReconcileRejectsAnAccountNameOwnedByAnotherBucket()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.LedgerAccounts.Add(new LedgerAccount { Id = "acct-growth", Name = "Savings", Bucket = "Growth" });
        await context.SaveChangesAsync();

        var result = await Service(context).ReconcileAsync(new(
            "op-duplicate-name", "Essentials", 0m,
            [new("acct-new", "Savings", LedgerAccountKind.Bank, false, 0m, 0m)]));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Single(context.LedgerAccounts);
    }

    [Theory]
    [InlineData(60, 80)]
    [InlineData(70, 60)]
    public async Task RewardsFreeBalanceCorrectionRejectsStaleOrUncoveredCommitments(
        int expectedCommitted, int target)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.LedgerAccounts.Add(new LedgerAccount { Id = "rewards", Name = "Rewards bank", Bucket = "Rewards", Kind = LedgerAccountKind.Bank });
        context.Transactions.Add(new Transaction
        {
            Id = "rewards-opening", Description = "Opening balance", Date = DateTime.UtcNow,
            Amount = 100m, Category = "Adjustment", LedgerCategory = "Rewards", AccountId = "rewards"
        });
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service", FundingBucket = "Rewards", TargetDate = DateTime.UtcNow.AddMonths(1),
            TargetAmount = 100m, EarmarkedAmount = 70m,
        });
        await context.SaveChangesAsync();

        var result = await Service(context).ReconcileAsync(new(
            "free-rewards", "Rewards", 100m,
            [new("rewards", "Rewards bank", LedgerAccountKind.Bank, false, 100m, target)],
            ExpectedCommitted: expectedCommitted));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Single(context.Transactions);
        Assert.Equal(70m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    // Commitments can be funded from any bucket, so a free-to-spend correction holds them in each.
    [Theory]
    [InlineData("Essentials", 60, 80)]
    [InlineData("Essentials", 70, 60)]
    [InlineData("Growth", 70, 60)]
    [InlineData("Stability", 60, 80)]
    public async Task FreeBalanceCorrectionRejectsStaleOrUncoveredCommitmentsInAnyBucket(
        string bucket, int expectedCommitted, int target)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.LedgerAccounts.Add(new LedgerAccount { Id = "acct", Name = "Bank", Bucket = bucket, Kind = LedgerAccountKind.Bank });
        context.Transactions.Add(new Transaction
        {
            Id = "opening", Description = "Opening balance", Date = DateTime.UtcNow,
            Amount = 100m, Category = "Adjustment", LedgerCategory = bucket, AccountId = "acct"
        });
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service", FundingBucket = bucket, TargetDate = DateTime.UtcNow.AddMonths(1),
            TargetAmount = 100m, EarmarkedAmount = 70m,
        });
        await context.SaveChangesAsync();

        var result = await Service(context).ReconcileAsync(new(
            "free-" + bucket, bucket, 100m,
            [new("acct", "Bank", LedgerAccountKind.Bank, false, 100m, target)],
            ExpectedCommitted: expectedCommitted));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Single(context.Transactions);
    }

    [Fact]
    public async Task EssentialsFreeBalanceCorrectionSucceedsAboveItsCommitments()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.LedgerAccounts.Add(new LedgerAccount { Id = "acct", Name = "Bank", Bucket = "Essentials", Kind = LedgerAccountKind.Bank });
        context.Transactions.Add(new Transaction
        {
            Id = "opening", Description = "Opening balance", Date = DateTime.UtcNow,
            Amount = 100m, Category = "Adjustment", LedgerCategory = "Essentials", AccountId = "acct"
        });
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service", FundingBucket = "Essentials", TargetDate = DateTime.UtcNow.AddMonths(1),
            TargetAmount = 100m, EarmarkedAmount = 70m,
        });
        await context.SaveChangesAsync();

        var result = await Service(context).ReconcileAsync(new(
            "free-essentials-ok", "Essentials", 100m,
            [new("acct", "Bank", LedgerAccountKind.Bank, false, 100m, 90m)],
            ExpectedCommitted: 70m));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.Equal(-10m, Assert.Single(result.Transactions!).Amount);
        Assert.Equal(70m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    // "Update balances" and any older client send no committed figure. The rule is the bucket's, not
    // the editor's, so it holds for them too.
    [Theory]
    [InlineData("Rewards", 60, false)]
    [InlineData("Rewards", 70, true)]
    [InlineData("Growth", 60, false)]
    [InlineData("Growth", 90, true)]
    public async Task ACorrectionThatNamesNoCommittedAmountStillCannotSpendIt(string bucket, int target, bool allowed)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await SeedBucketAsync(context, bucket, balance: 100m, earmarked: 70m);

        var result = await Service(context).ReconcileAsync(new(
            "update-balances", bucket, 100m,
            [new("acct", "Bank", LedgerAccountKind.Bank, false, 100m, target)]));

        Assert.Equal(allowed ? LedgerAccountMutationStatus.Success : LedgerAccountMutationStatus.Conflict, result.Status);
        if (!allowed) Assert.Equal($"{bucket} cannot go below what is committed to goals and bills.", result.Message);
        Assert.Equal(allowed ? 2 : 1, context.Transactions.Count());
    }

    // Spending can already have crossed the earmarks. Raising the total part of the way, or only
    // moving it between accounts, must stay possible or the shortfall could never be put right.
    [Theory]
    [InlineData(60, 0, true)]
    [InlineData(20, 30, true)]
    [InlineData(40, 0, false)]
    public async Task ABucketAlreadyShortCanBeRaisedOrRearrangedButNotLowered(int bank, int cash, bool allowed)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await SeedBucketAsync(context, "Rewards", balance: 50m, earmarked: 70m);

        var result = await Service(context).ReconcileAsync(new(
            "short-bucket", "Rewards", 50m,
            [
                new("acct", "Bank", LedgerAccountKind.Bank, false, 50m, bank),
                new("cash", "Cash", LedgerAccountKind.Cash, false, 0m, cash),
            ]));

        Assert.Equal(allowed ? LedgerAccountMutationStatus.Success : LedgerAccountMutationStatus.Conflict, result.Status);
    }

    [Fact]
    public async Task ANewCardsDebtCannotBeTakenOutOfCommittedMoney()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await SeedBucketAsync(context, "Rewards", balance: 100m, earmarked: 70m);

        var result = await Service(context).ReconcileAsync(new(
            "new-card", "Rewards", 100m,
            [
                new("acct", "Bank", LedgerAccountKind.Bank, false, 100m, 100m),
                new("card", "Visa", LedgerAccountKind.CreditCard, false, 0m, -40m),
            ]));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
    }

    // Bills alone do not lock Essentials: with no commitment there, its balance is edited directly.
    [Fact]
    public async Task ABucketWithoutCommitmentsCanBeCorrectedToAnyBalance()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await SeedBucketAsync(context, "Essentials", balance: 100m, earmarked: 0m);

        var result = await Service(context).ReconcileAsync(new(
            "essentials", "Essentials", 100m,
            [new("acct", "Bank", LedgerAccountKind.Bank, false, 100m, 5m)]));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
    }

    private static async Task SeedBucketAsync(AppDbContext context, string bucket, decimal balance, decimal earmarked)
    {
        context.LedgerAccounts.Add(new LedgerAccount { Id = "acct", Name = "Bank", Bucket = bucket, Kind = LedgerAccountKind.Bank });
        context.Transactions.Add(new Transaction
        {
            Id = "opening", Description = "Opening balance", Date = DateTime.UtcNow,
            Amount = balance, Category = "Adjustment", LedgerCategory = bucket, AccountId = "acct"
        });
        if (earmarked > 0m)
            context.SavingsGoals.Add(new SavingsGoal
            {
                Name = "Car service", FundingBucket = bucket, TargetDate = DateTime.UtcNow.AddMonths(1),
                TargetAmount = 100m, EarmarkedAmount = earmarked,
            });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task RewardsFreeBalanceCorrectionSucceedsWhenCommittedMatchesGoalsAndPendingBills()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        context.LedgerAccounts.AddRange(
            new LedgerAccount { Id = "rewards-main", Name = "Rewards bank", Bucket = "Rewards", Kind = LedgerAccountKind.Bank },
            new LedgerAccount { Id = "rewards-cash", Name = "Rewards cash", Bucket = "Rewards", Kind = LedgerAccountKind.Cash });
        context.Transactions.AddRange(
            new Transaction
            {
                Id = "rewards-opening-1", Description = "Opening balance", Date = DateTime.UtcNow,
                Amount = 1052.43m, Category = "Adjustment", LedgerCategory = "Rewards", AccountId = "rewards-main"
            },
            new Transaction
            {
                Id = "rewards-opening-2", Description = "Opening cash", Date = DateTime.UtcNow,
                Amount = 100m, Category = "Adjustment", LedgerCategory = "Rewards", AccountId = "rewards-cash"
            });
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service", FundingBucket = "Rewards", TargetDate = DateTime.UtcNow.AddMonths(1),
            TargetAmount = 500m, EarmarkedAmount = 400m,
        });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rec-rewards-1",
            Name = "Spotify",
            Amount = 87.25m,
            Category = "Subscriptions",
            LedgerCategory = "Rewards",
            AccountId = "rewards-main",
            Frequency = "Monthly",
            DueDate = today.Day,
            StartDate = today.ToString("yyyy-MM-dd"),
            NextDueDate = today.ToString("yyyy-MM-dd"),
            Active = true,
        });
        await context.SaveChangesAsync();

        // Committed = 400 + 87.25 = 487.25. Setting free-to-spend to 300 gives bucket total 787.25 (687.25 + 100).
        var result = await Service(context).ReconcileAsync(new(
            "free-rewards-ok", "Rewards", 1152.43m,
            [
                new("rewards-main", "Rewards bank", LedgerAccountKind.Bank, false, 1052.43m, 687.25m),
                new("rewards-cash", "Rewards cash", LedgerAccountKind.Cash, false, 100m, 100m),
            ],
            ExpectedCommitted: 487.25m));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        var adjustment = Assert.Single(result.Transactions!);
        Assert.Equal("rewards-main", adjustment.AccountId);
        Assert.Equal(-365.18m, adjustment.Amount);
        Assert.Equal(400m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task RewardsFreeBalanceCorrectionRejectsStalePendingRewardsBillExpectation()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        context.LedgerAccounts.Add(new LedgerAccount { Id = "rewards", Name = "Rewards bank", Bucket = "Rewards", Kind = LedgerAccountKind.Bank });
        context.Transactions.Add(new Transaction
        {
            Id = "rewards-opening", Description = "Opening balance", Date = DateTime.UtcNow,
            Amount = 500m, Category = "Adjustment", LedgerCategory = "Rewards", AccountId = "rewards"
        });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rec-rewards-stale",
            Name = "Treat club",
            Amount = 50m,
            Category = "Subscriptions",
            LedgerCategory = "Rewards",
            AccountId = "rewards",
            Frequency = "Monthly",
            DueDate = today.Day,
            StartDate = today.ToString("yyyy-MM-dd"),
            NextDueDate = today.ToString("yyyy-MM-dd"),
            Active = true,
        });
        await context.SaveChangesAsync();

        var result = await Service(context).ReconcileAsync(new(
            "free-rewards-bill-stale", "Rewards", 500m,
            [new("rewards", "Rewards bank", LedgerAccountKind.Bank, false, 500m, 450m)],
            ExpectedCommitted: 0m));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Single(context.Transactions);
    }

    [Fact]
    public async Task ReconcileAsync_ReturnsConflict409_WhenBucketTotalChangedUnderneathPreview()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var account = new LedgerAccount
        {
            Id = "acct-main",
            Name = "Main",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        context.Transactions.Add(new Transaction
        {
            Id = "tx-1",
            UserId = TestHelpers.DefaultUserId,
            Date = DateTime.UtcNow,
            PostedAt = DateTime.UtcNow,
            Description = "Initial",
            Category = "Adjustment",
            LedgerCategory = "Essentials",
            Amount = 100m,
            AccountId = "acct-main"
        });
        await context.SaveChangesAsync();

        // Request expects 50m bucket total, but actual is 100m => Stale preview 409
        var request = new LedgerAccountReconcileRequest(
            "op-stale-bucket",
            "Essentials",
            ExpectedBucketTotal: 50m,
            Targets:
            [
                new("acct-main", "Main", LedgerAccountKind.Bank, false, ExpectedCurrent: 50m, Target: 60m)
            ]);

        var result = await service.ReconcileAsync(request);
        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Contains("The bucket changed while this setup was open", result.Message);
    }

    [Fact]
    public async Task ReconcileAsync_ReturnsConflict409_WhenAccountBalanceChangedUnderneathPreview()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var a1 = new LedgerAccount { Id = "acct-1", Name = "Account 1", Bucket = "Essentials", Kind = LedgerAccountKind.Bank, UserId = TestHelpers.DefaultUserId };
        var a2 = new LedgerAccount { Id = "acct-2", Name = "Account 2", Bucket = "Essentials", Kind = LedgerAccountKind.Bank, UserId = TestHelpers.DefaultUserId };
        context.LedgerAccounts.AddRange(a1, a2);
        context.Transactions.AddRange(
            new Transaction { Id = "tx-1", UserId = TestHelpers.DefaultUserId, Date = DateTime.UtcNow, PostedAt = DateTime.UtcNow, Description = "1", Category = "Adjustment", LedgerCategory = "Essentials", Amount = 60m, AccountId = "acct-1" },
            new Transaction { Id = "tx-2", UserId = TestHelpers.DefaultUserId, Date = DateTime.UtcNow, PostedAt = DateTime.UtcNow, Description = "2", Category = "Adjustment", LedgerCategory = "Essentials", Amount = 40m, AccountId = "acct-2" }
        );
        await context.SaveChangesAsync();

        // Bucket total matches (100m), but individual expected currents differ (supposed to be 60 and 40, passed 70 and 30)
        var request = new LedgerAccountReconcileRequest(
            "op-stale-account",
            "Essentials",
            ExpectedBucketTotal: 100m,
            Targets:
            [
                new("acct-1", "Account 1", LedgerAccountKind.Bank, false, ExpectedCurrent: 70m, Target: 50m),
                new("acct-2", "Account 2", LedgerAccountKind.Bank, false, ExpectedCurrent: 30m, Target: 50m)
            ]);

        var result = await service.ReconcileAsync(request);
        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Contains("An account balance changed while this setup was open", result.Message);
    }

    [Fact]
    public async Task ReconcileAsync_PureRedistribution_CreatesOneAdjustmentPerChangedAccount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var a1 = new LedgerAccount { Id = "acct-1", Name = "Bank", Bucket = "Essentials", Kind = LedgerAccountKind.Bank, UserId = TestHelpers.DefaultUserId };
        var a2 = new LedgerAccount { Id = "acct-2", Name = "Cash", Bucket = "Essentials", Kind = LedgerAccountKind.Cash, UserId = TestHelpers.DefaultUserId };
        context.LedgerAccounts.AddRange(a1, a2);
        context.Transactions.AddRange(
            new Transaction { Id = "tx-1", UserId = TestHelpers.DefaultUserId, Date = DateTime.UtcNow, PostedAt = DateTime.UtcNow, Description = "1", Category = "Adjustment", LedgerCategory = "Essentials", Amount = 100m, AccountId = "acct-1" },
            new Transaction { Id = "tx-2", UserId = TestHelpers.DefaultUserId, Date = DateTime.UtcNow, PostedAt = DateTime.UtcNow, Description = "2", Category = "Adjustment", LedgerCategory = "Essentials", Amount = 0m, AccountId = "acct-2" }
        );
        await context.SaveChangesAsync();

        var request = new LedgerAccountReconcileRequest(
            "op-redistribute",
            "Essentials",
            ExpectedBucketTotal: 100m,
            Targets:
            [
                new("acct-1", "Bank", LedgerAccountKind.Bank, false, ExpectedCurrent: 100m, Target: 60m),
                new("acct-2", "Cash", LedgerAccountKind.Cash, false, ExpectedCurrent: 0m, Target: 40m)
            ]);

        var result = await service.ReconcileAsync(request);
        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.NotNull(result.Transactions);

        var transactions = result.Transactions!;
        Assert.Equal(2, transactions.Count);
        Assert.Collection(
            transactions,
            tx =>
            {
                Assert.Equal("reconcile-op-redistribute-adjustment-0", tx.Id);
                Assert.Equal("Adjustment", tx.Category);
                Assert.Equal("Essentials", tx.LedgerCategory);
                Assert.Equal(-40m, tx.Amount);
                Assert.Equal("acct-1", tx.AccountId);
                Assert.True(tx.IsAccountBalanceAdjustment);
            },
            tx =>
            {
                Assert.Equal("reconcile-op-redistribute-adjustment-1", tx.Id);
                Assert.Equal("Adjustment", tx.Category);
                Assert.Equal("Essentials", tx.LedgerCategory);
                Assert.Equal(40m, tx.Amount);
                Assert.Equal("acct-2", tx.AccountId);
                Assert.True(tx.IsAccountBalanceAdjustment);
            });
    }

    [Fact]
    public async Task ReconcileAsync_GenuineTotalCorrection_CreatesOneAdjustmentPerChangedAccount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var a1 = new LedgerAccount { Id = "acct-1", Name = "Bank", Bucket = "Essentials", Kind = LedgerAccountKind.Bank, UserId = TestHelpers.DefaultUserId };
        context.LedgerAccounts.Add(a1);
        context.Transactions.Add(
            new Transaction { Id = "tx-1", UserId = TestHelpers.DefaultUserId, Date = DateTime.UtcNow, PostedAt = DateTime.UtcNow, Description = "1", Category = "Adjustment", LedgerCategory = "Essentials", Amount = 100m, AccountId = "acct-1" }
        );
        await context.SaveChangesAsync();

        // Target total is 150m (diff = +50m bucket adjustment on acct-1, plus creating new acct-2 with target 30m)
        var request = new LedgerAccountReconcileRequest(
            "op-correction",
            "Essentials",
            ExpectedBucketTotal: 100m,
            Targets:
            [
                new("acct-1", "Bank", LedgerAccountKind.Bank, false, ExpectedCurrent: 100m, Target: 120m),
                new("acct-2", "Cash", LedgerAccountKind.Cash, false, ExpectedCurrent: 0m, Target: 30m)
            ]);

        var result = await service.ReconcileAsync(request);
        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.NotNull(result.Transactions);

        // Each changed account receives its own visible adjustment row.
        Assert.Equal(2, result.Transactions.Count);

        var adjustment = result.Transactions.Single(t => t.AccountId == "acct-1");
        Assert.Equal("reconcile-op-correction-adjustment-0", adjustment.Id);
        Assert.Equal(20m, adjustment.Amount);
        Assert.Equal("acct-1", adjustment.AccountId);
        Assert.Equal("Essentials", adjustment.LedgerCategory);
        Assert.True(adjustment.IsAccountBalanceAdjustment);

        var second = result.Transactions.Single(t => t.AccountId == "acct-2");
        Assert.Equal("reconcile-op-correction-adjustment-1", second.Id);
        Assert.Equal(30m, second.Amount);
        Assert.Equal("acct-2", second.AccountId);
        Assert.True(second.IsAccountBalanceAdjustment);
    }

    [Fact]
    public async Task ReconcileAsync_OmittedKindPreservesExistingAccountKind()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var account = new LedgerAccount
        {
            Id = "acct-cash",
            Name = "Cash",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Cash,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        await context.SaveChangesAsync();

        var result = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "op-preserve-kind",
            "Essentials",
            0m,
            [new("acct-cash", "Cash", null, false, 0m, 25m)]));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.Equal(LedgerAccountKind.Cash, context.LedgerAccounts.Single().Kind);
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotMixAnUndoOperationWithItsOriginal()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var account = new LedgerAccount
        {
            Id = "acct-idempotency",
            Name = "Main",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        await context.SaveChangesAsync();

        var original = new LedgerAccountReconcileRequest(
            "K",
            "Essentials",
            0m,
            [new("acct-idempotency", "Main", LedgerAccountKind.Bank, false, 0m, 25m)]);
        var first = await service.ReconcileAsync(original);
        Assert.Equal(LedgerAccountMutationStatus.Success, first.Status);

        var undo = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "K-undo",
            "Essentials",
            25m,
            [new("acct-idempotency", "Main", LedgerAccountKind.Bank, false, 25m, 0m)]));
        Assert.Equal(LedgerAccountMutationStatus.Success, undo.Status);

        var retry = await service.ReconcileAsync(original);
        Assert.Equal(LedgerAccountMutationStatus.Success, retry.Status);
        Assert.Collection(
            retry.Transactions!,
            transaction => Assert.Equal("reconcile-K-adjustment-0", transaction.Id));
    }

    [Fact]
    public async Task ReconcileAsync_ReturnsConflictWhenAccountIdentityChangedUnderneathPreview()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var account = new LedgerAccount
        {
            Id = "acct-stale-identity",
            Name = "Main",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        await context.SaveChangesAsync();

        account.Name = "Renamed elsewhere";
        await context.SaveChangesAsync();

        var result = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "op-stale-identity",
            "Essentials",
            0m,
            [new(
                "acct-stale-identity",
                "Main",
                LedgerAccountKind.Bank,
                false,
                0m,
                10m,
                ExpectedName: "Main",
                ExpectedKind: LedgerAccountKind.Bank,
                ExpectedIsArchived: false)]));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Contains("account changed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Renamed elsewhere", context.LedgerAccounts.Single().Name);
    }

    [Fact]
    public async Task ReconcileAsync_DisallowsNegativeTarget()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var account = new LedgerAccount
        {
            Id = "acct-negative",
            Name = "Main",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        await context.SaveChangesAsync();

        var result = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "op-neg",
            "Essentials",
            0m,
            [new("acct-negative", "Main", LedgerAccountKind.Bank, false, 0m, -10m)]));

        Assert.Equal(LedgerAccountMutationStatus.Invalid, result.Status);
        Assert.Contains("negative", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReconcileAsync_AllowsZeroTarget()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var account = new LedgerAccount
        {
            Id = "acct-zero",
            Name = "Main",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
            UserId = TestHelpers.DefaultUserId,
        };
        context.LedgerAccounts.Add(account);
        context.Transactions.Add(new Transaction
        {
            Id = "tx-init",
            UserId = TestHelpers.DefaultUserId,
            Date = DateTime.UtcNow,
            PostedAt = DateTime.UtcNow,
            Description = "Initial balance",
            Category = "Adjustment",
            LedgerCategory = "Essentials",
            Amount = 100m,
            AccountId = "acct-zero",
        });
        await context.SaveChangesAsync();

        var result = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "op-zero",
            "Essentials",
            100m,
            [new("acct-zero", "Main", LedgerAccountKind.Bank, false, 100m, 0m)]));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.NotNull(result.Transactions);
        var tx = Assert.Single(result.Transactions);
        Assert.Equal(-100m, tx.Amount);
    }
}
