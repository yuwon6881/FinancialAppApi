using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <summary>
    /// Adds a table and one empty column. No existing row is read or changed: a relief without a
    /// shared cap is measured against its own limit alone, exactly as before.
    /// </summary>
    public partial class AddTaxReliefSharedCaps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SharedCapId",
                table: "TaxReliefCategoryLimits",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TaxReliefSharedCaps",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    CapId = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Limit = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    TaxYear = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaxReliefSharedCaps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaxReliefSharedCaps_AppUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AppUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaxReliefSharedCaps_UserId_TaxYear_CapId",
                table: "TaxReliefSharedCaps",
                columns: new[] { "UserId", "TaxYear", "CapId" },
                unique: true);

            // Refresh answers "nothing changed" from this counter, so every table a refresh reads
            // has to bump it. See AddFinancialDataRevisions.
            migrationBuilder.Sql("""
                CREATE CONSTRAINT TRIGGER bump_financial_data_revision
                    AFTER INSERT OR UPDATE OR DELETE ON "TaxReliefSharedCaps" DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION bump_financial_data_revision();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaxReliefSharedCaps");

            migrationBuilder.DropColumn(
                name: "SharedCapId",
                table: "TaxReliefCategoryLimits");
        }
    }
}
