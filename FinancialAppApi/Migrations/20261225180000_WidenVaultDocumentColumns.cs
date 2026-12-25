using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations
{
    /// <summary>
    /// "OTHER" never fitted the three-character currency column, so saving a foreign receipt failed on
    /// PostgreSQL. The remembered transaction id is widened to the length the API accepts for one.
    /// Raising a varchar limit rewrites no rows, and the previous app version keeps working on it.
    /// </summary>
    public partial class WidenVaultDocumentColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "DetachedFromTransactionId",
                table: "VaultDocuments",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "AmountCurrency",
                table: "VaultDocuments",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(3)",
                oldMaxLength: 3);

            migrationBuilder.CreateIndex(
                name: "IX_VaultDocuments_UserId_DetachedFromTransactionId",
                table: "VaultDocuments",
                columns: new[] { "UserId", "DetachedFromTransactionId" },
                filter: "\"DetachedFromTransactionId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VaultDocuments_UserId_DetachedFromTransactionId",
                table: "VaultDocuments");

            // The narrower column cannot hold either value below, and PostgreSQL refuses to shorten a
            // column over a value that does not fit. An amount in a currency the old schema cannot
            // name must not come back as ringgit, so it goes back to needing entry.
            migrationBuilder.Sql(
                "UPDATE \"VaultDocuments\" SET \"Amount\" = NULL, \"AmountStatus\" = 'NotFound', " +
                "\"AmountCurrency\" = 'MYR' WHERE length(\"AmountCurrency\") > 3;");
            migrationBuilder.Sql(
                "UPDATE \"VaultDocuments\" SET \"DetachedFromTransactionId\" = NULL " +
                "WHERE length(\"DetachedFromTransactionId\") > 64;");
            // Those updates queue the deferred revision trigger, and PostgreSQL will not alter a table
            // that has trigger events waiting.
            migrationBuilder.Sql("SET CONSTRAINTS ALL IMMEDIATE;");

            migrationBuilder.AlterColumn<string>(
                name: "DetachedFromTransactionId",
                table: "VaultDocuments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(450)",
                oldMaxLength: 450,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "AmountCurrency",
                table: "VaultDocuments",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(10)",
                oldMaxLength: 10);
        }
    }
}
