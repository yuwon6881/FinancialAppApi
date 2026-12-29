using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FinancialAppApi.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229030000_RebuildCycleBalancesForStabilityRules")]
public sealed class RebuildCycleBalancesForStabilityRules : Migration
{
    // Balance corrections now count towards the Stability IOU, and each withdrawal is repaid on its
    // own plan instead of the oldest first. Every cached cycle was replayed under the old rules.
    // CycleBalance is derived, so drop it and let readers rebuild it from the ledger.
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DELETE FROM \"CycleBalances\";");

    // The cache rebuilds under whichever rules the running code applies.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DELETE FROM \"CycleBalances\";");
}
