using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <inheritdoc />
    public partial class ExpandSavingsGoalFundingBuckets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_savingsgoals_fundingbucket",
                table: "SavingsGoals");

            migrationBuilder.AddCheckConstraint(
                name: "ck_savingsgoals_fundingbucket",
                table: "SavingsGoals",
                sql: "\"FundingBucket\" IN ('Essentials', 'Growth', 'Stability', 'Rewards')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_savingsgoals_fundingbucket",
                table: "SavingsGoals");

            migrationBuilder.AddCheckConstraint(
                name: "ck_savingsgoals_fundingbucket",
                table: "SavingsGoals",
                sql: "\"FundingBucket\" IN ('Essentials', 'Rewards')");
        }
    }
}
