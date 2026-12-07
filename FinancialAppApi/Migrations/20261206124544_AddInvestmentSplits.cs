using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <inheritdoc />
    public partial class AddInvestmentSplits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "SplitFrom",
                table: "InvestmentTransactions",
                type: "numeric(28,10)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SplitTo",
                table: "InvestmentTransactions",
                type: "numeric(28,10)",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_investmenttransactions_split_ratio",
                table: "InvestmentTransactions",
                sql: "(\"Type\" = 'Split' AND \"SplitFrom\" > 0 AND \"SplitTo\" > 0) OR (\"Type\" <> 'Split' AND \"SplitFrom\" IS NULL AND \"SplitTo\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_investmenttransactions_split_ratio",
                table: "InvestmentTransactions");

            migrationBuilder.DropColumn(
                name: "SplitFrom",
                table: "InvestmentTransactions");

            migrationBuilder.DropColumn(
                name: "SplitTo",
                table: "InvestmentTransactions");
        }
    }
}
