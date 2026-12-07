using FinancialAppApi.Migrations;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace FinancialAppApi.Tests;

public class ReleaseEssentialsCommitmentsMigrationTests
{
    [Fact]
    public void Up_DeletesOnlyOpenEssentialsCommitments()
    {
        var operation = Assert.Single(new ReleaseEssentialsCommitments().UpOperations);
        var sql = Assert.IsType<SqlOperation>(operation).Sql;

        // Releasing is the Delete action: the row goes and its earmark is free Essentials money
        // again. Finished commitments are history and Rewards commitments are untouched.
        Assert.Contains("DELETE FROM \"SavingsGoals\"", sql);
        Assert.Contains($"\"FundingBucket\" = '{SavingsGoalFundingBucket.Essentials}'", sql);
        Assert.Contains($"\"Status\" = '{SavingsGoalStatus.Active}'", sql);
        Assert.DoesNotContain("Transactions", sql);
        Assert.DoesNotContain("UPDATE", sql, StringComparison.OrdinalIgnoreCase);
    }
}
