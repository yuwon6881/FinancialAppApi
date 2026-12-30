using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;

namespace FinancialAppApi.Tests;

public class LedgerAccountServiceTests
{
    private static LedgerAccountService Service(AppDbContext context) => new(
        context,
        new LedgerAccountBalanceService(context),
        new CycleBalanceService(context));

    private static LedgerAccountMutation Mutation(
        string id,
        string name,
        bool isArchived = false,
        decimal openingAmount = 0m) => new(
        id,
        name,
        "Essentials",
        LedgerAccountKind.Bank,
        isArchived,
        openingAmount);

    [Fact]
    public async Task MultipleAccountsCanBeCreatedWithoutDefaultMarkers()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var first = await service.CreateAsync(Mutation("acct-first", "Main bank"));
        var second = await service.CreateAsync(Mutation("acct-second", "Cash tin"));

        Assert.Equal(LedgerAccountMutationStatus.Success, first.Status);
        Assert.Equal(LedgerAccountMutationStatus.Success, second.Status);
        Assert.Equal(2, context.LedgerAccounts.Count());
    }

    [Fact]
    public async Task OpeningBalanceUsesUtcTransactionDate()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var result = await service.CreateAsync(Mutation("acct-opening", "Main bank", openingAmount: 125m));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        var openingTransaction = context.Transactions.Single(transaction => transaction.Id == "acct-opening-opening");
        Assert.Equal(DateTimeKind.Utc, openingTransaction.Date.Kind);
    }

    [Fact]
    public async Task ReconcileAsync_RepeatedOperationReturnsTheOriginalAdjustment()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-main", "Main bank"));
        var request = new LedgerAccountReconcileRequest(
            "setup-1",
            "Essentials",
            0m,
            [new(
                "acct-main",
                "Main bank",
                LedgerAccountKind.Bank,
                false,
                0m,
                25m)]);

        var first = await service.ReconcileAsync(request);
        var repeated = await service.ReconcileAsync(request);

        Assert.Equal(LedgerAccountMutationStatus.Success, first.Status);
        Assert.Equal(LedgerAccountMutationStatus.Success, repeated.Status);
        var adjustment = Assert.Single(first.Transactions!);
        Assert.Equal("reconcile-setup-1-adjustment-0", adjustment.Id);
        Assert.Equal(adjustment, Assert.Single(repeated.Transactions!));
        Assert.Single(context.Transactions.Where(transaction => transaction.Id == adjustment.Id));
    }

    [Fact]
    public async Task ArchivingOneOfSeveralAccountsLeavesTheOthersOpen()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-first", "Main bank"));
        await service.CreateAsync(Mutation("acct-second", "Cash tin"));

        var result = await service.UpdateAsync(
            "acct-first",
            Mutation("acct-first", "Main bank", isArchived: true));

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        var accounts = await service.GetAccountsAsync();
        Assert.True(accounts.Single(account => account.Id == "acct-first").IsArchived);
        Assert.False(accounts.Single(account => account.Id == "acct-second").IsArchived);
    }

    [Fact]
    public async Task EditingAnAccountOfAMultiAccountBucketKeepsItsPlacement()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-first", "Main bank"));
        await service.CreateAsync(Mutation("acct-second", "Cash tin"));

        var result = await service.UpdateAsync(
            "acct-first",
            Mutation("acct-first", "Main bank") with { Kind = LedgerAccountKind.EWallet });

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        var accounts = await service.GetAccountsAsync();
        var edited = accounts.Single(account => account.Id == "acct-first");
        Assert.Equal(LedgerAccountKind.EWallet, edited.Kind);
        Assert.Equal("Essentials", edited.Bucket);
    }

    [Fact]
    public async Task EditingASecondAccountLeavesTheFirstAccountAlone()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-first", "Main bank"));
        await service.CreateAsync(Mutation("acct-second", "Cash tin"));

        var result = await service.UpdateAsync(
            "acct-second",
            Mutation("acct-second", "Cash tin") with { Kind = LedgerAccountKind.Cash });

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        var accounts = await service.GetAccountsAsync();
        Assert.False(accounts.Single(account => account.Id == "acct-first").IsArchived);
    }

    [Fact]
    public async Task ArchivingTheLastOpenAccountReturnsConflict()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-only", "Main bank"));

        var result = await service.UpdateAsync(
            "acct-only",
            Mutation("acct-only", "Main bank", isArchived: true));

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.Equal("Every bucket needs one open account. Add another before closing this one.", result.Message);
        Assert.False(context.LedgerAccounts.Single().IsArchived);
    }

    [Fact]
    public async Task DeleteWithLedgerActivityReturnsConflictAndLeavesTheAccount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-used", "Main bank"));
        context.Transactions.Add(new Transaction
        {
            Id = "tx-used",
            Date = new DateTime(2026, 8, 1),
            Description = "Lunch",
            Category = "Food",
            LedgerCategory = "Essentials",
            Amount = -10m,
            AccountId = "acct-used",
        });
        await context.SaveChangesAsync();

        var result = await service.DeleteAsync("acct-used");

        Assert.Equal(LedgerAccountMutationStatus.Conflict, result.Status);
        Assert.NotNull(await context.LedgerAccounts.FindAsync("acct-used"));
    }

    [Fact]
    public async Task AnEditFromADeviceThatWasOffline_KeepsWhatWasChangedOnAnotherOne()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        var card = new LedgerAccountMutation(
            "acct-card", "Visa", "Essentials", LedgerAccountKind.CreditCard, false,
            CreditLimit: 5_000m, HasCreditLimit: true, StatementDay: 12, HasStatementDay: true);
        await service.CreateAsync(card);
        await service.UpdateAsync("acct-card", card with { Name = "Visa Gold", CreditLimit = 8_000m }, seen: card);

        // The phone still shows "Visa" with a limit of 5,000, and only moves its statement day.
        var result = await service.UpdateAsync("acct-card", card with { StatementDay = 20 }, seen: card);

        Assert.Equal(LedgerAccountMutationStatus.Success, result.Status);
        Assert.Equal(("Visa Gold", 8_000m, 20),
            (result.Account!.Name, result.Account.CreditLimit!.Value, result.Account.StatementDay!.Value));

        var cleared = await service.UpdateAsync("acct-card", card with { CreditLimit = null }, seen: card);
        Assert.Null(cleared.Account!.CreditLimit);
        Assert.Equal(20, cleared.Account.StatementDay);
    }

    [Fact]
    public async Task RenamingFromADeviceThatWasOffline_DoesNotReopenAnAccountClosedElsewhere()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);
        await service.CreateAsync(Mutation("acct-first", "Main bank"));
        await service.CreateAsync(Mutation("acct-second", "Cash tin"));
        await service.UpdateAsync("acct-second", Mutation("acct-second", "Cash tin", isArchived: true));

        var result = await service.UpdateAsync(
            "acct-second", Mutation("acct-second", "Coin jar"), seen: Mutation("acct-second", "Cash tin"));

        Assert.Equal("Coin jar", result.Account!.Name);
        Assert.True(result.Account.IsArchived);
    }

    [Fact]
    public async Task UndoingTheDeletionOfAClosedAccount_BringsItBackClosed()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var closed = await service.CreateAsync(Mutation("acct-old", "Old bank", isArchived: true));
        var inUse = await service.CreateAsync(Mutation("acct-new", "New bank", isArchived: true) with { OpeningAmount = 50m });

        Assert.True(closed.Account!.IsArchived);
        Assert.False(inUse.Account!.IsArchived);
    }

    [Fact]
    public async Task ACorrectionRefusesANameTheAccountCouldNotBeSavedWith()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = Service(context);

        var result = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "long-name", "Essentials", 0m,
            [new("acct-new", new string('a', FinancialConstants.MaxNameLength + 1), LedgerAccountKind.Bank, false, 0m, 25m)]));

        Assert.Equal(LedgerAccountMutationStatus.Invalid, result.Status);
        Assert.Empty(context.LedgerAccounts);
    }
}
