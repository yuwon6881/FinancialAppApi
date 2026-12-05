using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <inheritdoc />
    public partial class AddRecurringPaymentAmountModeCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "ck_recurringpayments_amountmode",
                table: "RecurringPayments",
                sql: "\"AmountMode\" IN ('Fixed', 'Manual', 'Last', 'Average')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_recurringpayments_amountmode",
                table: "RecurringPayments");
        }
    }
}
