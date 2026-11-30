using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FinancialAppApi.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201010000_AddFinancialDataRevisions")]
public sealed class AddFinancialDataRevisions : Migration
{
    // The app never writes this table through EF. A single row per user gives Neon a stable
    // replica identity and tracks only user-visible data every refresh slice reads. Derived
    // caches, market data, jobs, and auth bookkeeping stay out so a read can never bump it.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "FinancialDataRevisions" (
            "UserId" text PRIMARY KEY REFERENCES "AppUsers" ("Id") ON DELETE CASCADE,
            "Revision" bigint NOT NULL,
            "LastTransaction" text NOT NULL
        );

        CREATE FUNCTION bump_financial_data_revision() RETURNS trigger LANGUAGE plpgsql AS $$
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

            -- During a cascading account delete the parent is already gone. The revision
            -- cascades with it, so avoid inserting it again from a child's DELETE trigger.
            INSERT INTO "FinancialDataRevisions" ("UserId", "Revision", "LastTransaction")
            SELECT "Id", 1, pg_current_xact_id()::text FROM "AppUsers" WHERE "Id" = owner_id
            ON CONFLICT ("UserId") DO UPDATE
                SET "Revision" = "FinancialDataRevisions"."Revision" + 1,
                    "LastTransaction" = EXCLUDED."LastTransaction"
                WHERE "FinancialDataRevisions"."LastTransaction" <> EXCLUDED."LastTransaction";
            RETURN NULL;
        END;
        $$;

        DO $$
        DECLARE
            table_name text;
        BEGIN
            FOREACH table_name IN ARRAY ARRAY[
                'Transactions', 'LedgerAccounts', 'RecurringPayments', 'RecurringPaymentOccurrences',
                'FinancialSettings', 'TransactionCategories', 'CategorySpendingGuides', 'WishlistItems',
                'SavingsGoals', 'SavingsGoalCompletions', 'SavingsGoalFundingActions', 'Loans', 'LoanRepaymentActions',
                'StabilityPlanRevisions', 'InvestmentAccounts', 'InvestmentInstruments', 'InvestmentInstrumentMarketMappings',
                'InvestmentPlans', 'InvestmentTransactions', 'InvestmentCashFlows', 'VaultDocuments',
                'TaxReliefCategoryLimits', 'TaxReliefEmptyYears'
            ] LOOP
                EXECUTE format('CREATE CONSTRAINT TRIGGER bump_financial_data_revision '
                    'AFTER INSERT OR UPDATE OR DELETE ON %I DEFERRABLE INITIALLY DEFERRED '
                    'FOR EACH ROW EXECUTE FUNCTION bump_financial_data_revision()', table_name);
            END LOOP;
        END;
        $$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION bump_financial_data_revision() CASCADE;
        DROP TABLE "FinancialDataRevisions";
        """);
}
