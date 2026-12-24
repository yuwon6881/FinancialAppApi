using FinancialAppApi.Models;
using FinancialAppApi.Services.Accounts;

namespace FinancialAppApi.Tests;

// Core account attribution cases live in Parity/AccountAttributionParityTests (account-attribution.cases.json).
public class LedgerAccountAttributionTests
{
    private static LedgerAccount Account(string id, string bucket, bool isArchived = false) => new()
    {
        Id = id,
        Name = id,
        Bucket = bucket,
        Kind = LedgerAccountKind.Bank,
        IsArchived = isArchived,
    };

    [Fact]
    public void AClosedAccountKeepsTheLegsItAlreadyHas()
    {
        var account = Account("closed", "Essentials", isArchived: true);

        Assert.Equal(-80m, LedgerAccountAttribution.GetAccountAmount(
            new Transaction { LedgerCategory = "Essentials", Amount = -80m, AccountId = account.Id },
            account,
            new Dictionary<string, LedgerAccount> { [account.Id] = account }));
    }

    [Fact]
    public void IncomeSplitUsesTheBucketShareNotTheRawSalaryAmount()
    {
        var account = Account("essentials", "Essentials");

        Assert.Equal(500m, LedgerAccountAttribution.GetAccountAmount(
            new Transaction { LedgerCategory = "IncomeSplit:50,25,15,10", Amount = 1000m, AccountId = account.Id },
            account,
            new Dictionary<string, LedgerAccount> { [account.Id] = account }));
    }

    [Fact]
    public void IncomeAndDiscardedRowsHaveNoAccountLeg()
    {
        var account = Account("essentials", "Essentials");
        var all = new Dictionary<string, LedgerAccount> { [account.Id] = account };

        Assert.Equal(0m, LedgerAccountAttribution.GetAccountAmount(
            new Transaction { LedgerCategory = "Income", Amount = 1000m }, account, all));
        Assert.Equal(0m, LedgerAccountAttribution.GetAccountAmount(
            new Transaction { LedgerCategory = "Discarded", Amount = -100m }, account, all));
    }

    [Fact]
    public void UntrackedLegIsNotAssignedToAnAccount()
    {
        var account = Account("account", "Essentials");
        var all = new Dictionary<string, LedgerAccount> { [account.Id] = account };
        var transaction = new Transaction { LedgerCategory = "Essentials", Amount = -25m };

        Assert.Equal(0m, LedgerAccountAttribution.GetAccountAmount(transaction, account, all));
        Assert.Null(LedgerAccountAttribution.GetPlacementAccountId(
            transaction,
            "Rewards",
            all));
    }
}
