using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using FinancialAppApi.Database;

#nullable disable

namespace FinancialAppApi.Migrations;

/// <summary>
/// Commitments are funded from Rewards only; Essentials money is planned through bills. Each open
/// Essentials commitment is released exactly as the Delete action would release it: the row goes,
/// so its earmark stops being claimed and the money is free Essentials money again. Nothing moves
/// between buckets and no ledger row changes. Finished commitments stay as history, which is why
/// the funding-bucket check constraint still admits Essentials.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261206130000_ReleaseEssentialsCommitments")]
public partial class ReleaseEssentialsCommitments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM "SavingsGoals"
            WHERE "FundingBucket" = 'Essentials'
              AND "Status" = 'active';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A released commitment's earmark has already returned to free Essentials money and may
        // have been spent since, so the rows cannot be reconstructed.
    }
}
