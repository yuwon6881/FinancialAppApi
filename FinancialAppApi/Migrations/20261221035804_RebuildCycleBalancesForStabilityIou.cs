using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <inheritdoc />
    public partial class RebuildCycleBalancesForStabilityIou : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every non-adjustment inflow (the salary share included) now repays the Stability IOU, and
            // only withdrawals that still owe money carry between cycles. Each cached outstanding figure
            // was replayed under the old rule. CycleBalance is derived, so drop it and let readers rebuild
            // it lazily from authoritative history.
            migrationBuilder.Sql("DELETE FROM \"CycleBalances\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The cache rebuilds under whichever rule the running code applies.
            migrationBuilder.Sql("DELETE FROM \"CycleBalances\";");
        }
    }
}
