using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <summary>
    /// Adds one column that starts false. Every device already registered keeps receiving exactly
    /// what it does now until its app says it has a notification category for each kind.
    /// </summary>
    public partial class AddPushKindChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "KindChannels",
                table: "PushSubscriptions",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KindChannels",
                table: "PushSubscriptions");
        }
    }
}
