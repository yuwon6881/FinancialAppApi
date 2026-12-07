using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using FinancialAppApi.Database;

#nullable disable

namespace FinancialAppApi.Migrations;

/// <summary>
/// Plan revisions recorded only the Stability target and share, so a salary re-saved after an
/// Essentials, Growth, Rewards or redirect change was split with today's values. The revision now
/// carries the whole plan. Until now every salary has been split with the current settings for
/// those values, so each existing revision is stamped with them: behaviour is unchanged today,
/// and a later edit no longer reaches back into salaries posted before it.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261207090000_DateTheWholeIncomePlan")]
public partial class DateTheWholeIncomePlan : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "EssentialsAlloc",
            table: "StabilityPlanRevisions",
            type: "numeric",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "GrowthAlloc",
            table: "StabilityPlanRevisions",
            type: "numeric",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "RewardsAlloc",
            table: "StabilityPlanRevisions",
            type: "numeric",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StabilityOverflowRedirect",
            table: "StabilityPlanRevisions",
            type: "text",
            nullable: true);

        // A queued plan change looks up rows recorded since it was made; without this the read
        // would scan every transaction the account has ever had.
        migrationBuilder.CreateIndex(
            name: "IX_Transactions_UserId_PostedAt",
            table: "Transactions",
            columns: new[] { "UserId", "PostedAt" });

        migrationBuilder.Sql("""
            UPDATE "StabilityPlanRevisions" revision
            SET "EssentialsAlloc" = settings."EssentialsAlloc",
                "GrowthAlloc" = settings."GrowthAlloc",
                "RewardsAlloc" = settings."RewardsAlloc",
                "StabilityOverflowRedirect" = settings."StabilityOverflowRedirect"
            FROM "FinancialSettings" settings
            WHERE settings."UserId" = revision."UserId";
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_Transactions_UserId_PostedAt", table: "Transactions");
        migrationBuilder.DropColumn(name: "EssentialsAlloc", table: "StabilityPlanRevisions");
        migrationBuilder.DropColumn(name: "GrowthAlloc", table: "StabilityPlanRevisions");
        migrationBuilder.DropColumn(name: "RewardsAlloc", table: "StabilityPlanRevisions");
        migrationBuilder.DropColumn(name: "StabilityOverflowRedirect", table: "StabilityPlanRevisions");
    }
}
