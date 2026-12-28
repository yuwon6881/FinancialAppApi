using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FinancialAppApi.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228040000_AddFinancialDataTableRevisions")]
public sealed class AddFinancialDataTableRevisions : Migration
{
    // FinancialDataRevisions says that something changed. This says where, so a refresh can answer
    // with only the parts that moved. It is a separate table because Neon publishes the other one.
    // A table with no row here has not changed since this migration, which is before any client
    // could have been handed a revision to compare against.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "FinancialDataTableRevisions" (
            "UserId" text NOT NULL REFERENCES "AppUsers" ("Id") ON DELETE CASCADE,
            "TableName" text NOT NULL,
            "Revision" bigint NOT NULL,
            PRIMARY KEY ("UserId", "TableName")
        );

        CREATE OR REPLACE FUNCTION bump_financial_data_revision() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
            owner_id text;
            current_revision bigint;
        BEGIN
            IF TG_OP = 'DELETE' THEN
                owner_id := OLD."UserId";
            ELSE
                owner_id := NEW."UserId";
                IF TG_OP = 'UPDATE' THEN
                    IF TG_TABLE_NAME = 'FinancialSettings' THEN
                        IF to_jsonb(OLD) - 'SelectedMonth' - 'SelectedYear' - 'LastSummaryCycleSeen'
                            = to_jsonb(NEW) - 'SelectedMonth' - 'SelectedYear' - 'LastSummaryCycleSeen' THEN
                            RETURN NULL;
                        END IF;
                    ELSIF OLD IS NOT DISTINCT FROM NEW THEN
                        RETURN NULL;
                    END IF;
                END IF;
            END IF;

            -- During a cascading account delete the parent is already gone. The revision
            -- cascades with it, so avoid inserting it again from a child's DELETE trigger.
            INSERT INTO "FinancialDataRevisions" ("UserId", "Revision", "LastTransaction")
            SELECT "Id", 1, pg_current_xact_id()::text FROM "AppUsers" WHERE "Id" = owner_id
            ON CONFLICT ("UserId") DO UPDATE
                SET "Revision" = "FinancialDataRevisions"."Revision" + 1,
                    "LastTransaction" = EXCLUDED."LastTransaction"
                WHERE "FinancialDataRevisions"."LastTransaction" <> EXCLUDED."LastTransaction";

            -- The upsert above holds the account's row until commit, so no other transaction can
            -- take this revision number, and a reader sees both tables move together.
            SELECT "Revision" INTO current_revision FROM "FinancialDataRevisions" WHERE "UserId" = owner_id;
            IF current_revision IS NULL THEN
                RETURN NULL;
            END IF;
            INSERT INTO "FinancialDataTableRevisions" ("UserId", "TableName", "Revision")
            VALUES (owner_id, TG_TABLE_NAME, current_revision)
            ON CONFLICT ("UserId", "TableName") DO UPDATE
                SET "Revision" = EXCLUDED."Revision"
                WHERE "FinancialDataTableRevisions"."Revision" <> EXCLUDED."Revision";
            RETURN NULL;
        END;
        $$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION bump_financial_data_revision() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
            owner_id text;
        BEGIN
            IF TG_OP = 'DELETE' THEN
                owner_id := OLD."UserId";
            ELSE
                owner_id := NEW."UserId";
                IF TG_OP = 'UPDATE' THEN
                    IF TG_TABLE_NAME = 'FinancialSettings' THEN
                        IF to_jsonb(OLD) - 'SelectedMonth' - 'SelectedYear' - 'LastSummaryCycleSeen'
                            = to_jsonb(NEW) - 'SelectedMonth' - 'SelectedYear' - 'LastSummaryCycleSeen' THEN
                            RETURN NULL;
                        END IF;
                    ELSIF OLD IS NOT DISTINCT FROM NEW THEN
                        RETURN NULL;
                    END IF;
                END IF;
            END IF;

            INSERT INTO "FinancialDataRevisions" ("UserId", "Revision", "LastTransaction")
            SELECT "Id", 1, pg_current_xact_id()::text FROM "AppUsers" WHERE "Id" = owner_id
            ON CONFLICT ("UserId") DO UPDATE
                SET "Revision" = "FinancialDataRevisions"."Revision" + 1,
                    "LastTransaction" = EXCLUDED."LastTransaction"
                WHERE "FinancialDataRevisions"."LastTransaction" <> EXCLUDED."LastTransaction";
            RETURN NULL;
        END;
        $$;

        DROP TABLE "FinancialDataTableRevisions";
        """);
}
