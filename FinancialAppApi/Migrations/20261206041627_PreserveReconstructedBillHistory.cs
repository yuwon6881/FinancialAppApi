using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <inheritdoc />
    public partial class PreserveReconstructedBillHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Reconstructed",
                table: "RecurringPaymentOccurrences",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_RecurringPaymentOccurrences_UserId_OccurrenceDate",
                table: "RecurringPaymentOccurrences",
                columns: new[] { "UserId", "OccurrenceDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RecurringPaymentOccurrences_UserId_OccurrenceDate",
                table: "RecurringPaymentOccurrences");

            migrationBuilder.DropColumn(
                name: "Reconstructed",
                table: "RecurringPaymentOccurrences");
        }
    }
}
