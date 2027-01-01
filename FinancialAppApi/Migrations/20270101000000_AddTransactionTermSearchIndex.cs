using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinancialAppApi.Migrations;

// The trigram indexes from AddTransactionSearchTrgmIndexes are on the columns as they are, and the
// every-cycle word search looks through all three at once with case and accents folded, so none of
// them could serve it. This one is on that folded text. PostgreSQL uses it only while the expression
// is the one TransactionTermSearch sends, which the performance project checks on a real server.
//
// Raw SQL, like the others: an expression index is not represented in the EF model, so there is no
// matching ModelSnapshot change. It changes no data, and the version already running ignores it.
[DbContext(typeof(AppDbContext))]
[Migration("20270101000000_AddTransactionTermSearchIndex")]
public partial class AddTransactionTermSearchIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE EXTENSION IF NOT EXISTS pg_trgm;
        CREATE INDEX IF NOT EXISTS "IX_Transactions_TermSearch_trgm" ON "Transactions" USING gin (
            lower(regexp_replace(
                pg_catalog.normalize("Description" || ' ' || "Category" || ' ' || "LedgerCategory", 'NFD'),
                E'[\u0300-\u036f]', '', 'g')) gin_trgm_ops);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_Transactions_TermSearch_trgm";""");
}
