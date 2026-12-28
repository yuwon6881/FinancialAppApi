using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinancialAppApi.Contracts;
using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using FinancialAppApi.Extensions;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

/// <summary>
/// A refresh answers "nothing changed" from counters the database keeps, so two things have to hold
/// on real PostgreSQL: a slice must not read a table its list in <see cref="RefreshSliceTables"/>
/// leaves out, and the counters must say exactly which slices a change touched.
/// </summary>
internal static partial class FreshnessCheck
{
    // Read by a slice without being able to make its answer stale: the account row itself, balances
    // recomputed from the tables on the list, and prices, which the token's own stamp covers.
    private static readonly HashSet<string> Exempt =
    [
        "AppUsers", "CycleBalances", "MarketPriceBars", "FxRateBars", "MarketSeriesCoverages", "InvestmentPeriodSnapshots",
        "FinancialDataRevisions", "FinancialDataTableRevisions",
    ];

    /// <summary>Runs every slice against a fully seeded account and compares the SQL with the lists.</summary>
    internal static async Task VerifyTablesAsync(string connectionString, string userId)
    {
        var recorder = new TableRecorder();
        await using var app = BuildApp(connectionString, recorder);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            // This database is created from the model, which leaves the counters to the migrations.
            await connection.OpenAsync();
            await using var counters = new NpgsqlCommand("""
                CREATE TABLE "FinancialDataRevisions" ("UserId" text, "Revision" bigint);
                CREATE TABLE "FinancialDataTableRevisions" ("UserId" text, "TableName" text, "Revision" bigint);
                """, connection);
            await counters.ExecuteNonQueryAsync();
        }

        var running = CategoryAttributionService.GetCycleMonthAndYearForDate(DateTime.UtcNow.AddHours(8), PerformanceSeed.CycleDay);
        var gaps = new List<string>();
        foreach (var slice in RefreshSliceNames.All)
        {
            // A past cycle, then the running one, which alone reads goals. Each twice, because the first
            // answer may fill a cache table and take a different path from the next.
            foreach (var (month, year) in new[] { ("Jul", 2026), ("Jul", 2026), running, running })
            {
                recorder.Clear();
                // A mark that fits nothing makes the server compare and then send the slice again.
                await RefreshAsync(app, userId, slice, since: "first", month: month, year: year);
                var unlisted = recorder.Tables.Except(RefreshSliceTables.For(slice)).Except(Exempt).Order().ToList();
                if (unlisted.Count > 0) gaps.Add($"{slice} reads {string.Join(", ", unlisted)}");
            }
        }
        Require(gaps.Count == 0, $"RefreshSliceTables does not list every table a slice reads: {string.Join("; ", gaps)}.");
    }

    /// <summary>Follows one account through its changes on a migrated database.</summary>
    internal static async Task VerifyChangesAsync(string connectionString, string userId)
    {
        await using var app = BuildApp(connectionString, new TableRecorder());
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var all = string.Join(',', RefreshSliceNames.All);
        // Reading may settle a due bill or fill a cache once. After that it must stay quiet.
        await RefreshAsync(app, userId, all);
        var first = await RefreshAsync(app, userId, all);
        Require(first.Changed is null, "A refresh with nothing to compare must not claim to have compared.");
        Require(first.Dashboard is not null && first.Loans is not null && first.Documents is not null, "It must return every slice.");

        var quiet = await RefreshAsync(app, userId, all, first.Freshness);
        Require(quiet.Freshness == first.Freshness, "Reading must not count as a change.");
        ExpectChanged(quiet, [], "Nothing changed");
        Require(quiet.Dashboard is null && quiet.Loans is null && quiet.Investments is null, "An unchanged refresh must carry no slice.");

        var forced = await RefreshAsync(app, userId, all, first.Freshness, force: RefreshSliceNames.Loans);
        ExpectChanged(forced, [], "Nothing changed");
        Require(forced.Loans is not null && forced.Dashboard is null, "A forced slice must come back on its own.");

        await ExecuteAsync(connection, """UPDATE "Transactions" SET "Description" = 'Edited elsewhere' WHERE "UserId" = $1""", userId);
        var edited = await RefreshAsync(app, userId, all, first.Freshness);
        var editedSlices = edited.Changed ?? [];
        Require(editedSlices.Contains(RefreshSliceNames.Core) && edited.Transactions is not null, "A ledger change must return the core.");
        Require(!editedSlices.Contains(RefreshSliceNames.Wishlist) && !editedSlices.Contains(RefreshSliceNames.Documents)
            && edited.Wishlist is null && edited.Documents is null, "A ledger change must leave unrelated slices out.");
        ExpectChanged(await RefreshAsync(app, userId, all, edited.Freshness), [], "The newer answer already holds that change");

        await ExecuteAsync(connection,
            """INSERT INTO "TaxReliefEmptyYears" ("UserId", "TaxYear") VALUES ($1, 2024)""", userId);
        ExpectChanged(await RefreshAsync(app, userId, all, edited.Freshness), [RefreshSliceNames.Documents], "Only the vault changed");
        // Another instance can hold a category list from before the change, and the client keeps what it
        // gets until the table moves again. Writing past the app leaves this instance's copy just as old.
        var beforeCategory = await RefreshAsync(app, userId, all, edited.Freshness);
        await ExecuteAsync(connection, """
            INSERT INTO "TransactionCategories" ("Id", "UserId", "Name", "Type") VALUES ('cat-elsewhere', $1, 'Added elsewhere', 'outflow')
            """, userId);
        var withCategory = await RefreshAsync(app, userId, all, beforeCategory.Freshness);
        Require(JsonSerializer.Serialize(withCategory.Categories).Contains("Added elsewhere", StringComparison.Ordinal),
            "A changed category list must not come from an older cached copy.");
        // A device that missed every change hears about all of them.
        var behind = await RefreshAsync(app, userId, all, first.Freshness);
        var missed = behind.Changed ?? [];
        Require(missed.Contains(RefreshSliceNames.Core) && missed.Contains(RefreshSliceNames.Documents),
            "Every change after the token must be reported, not only the last.");

        var otherCycle = await RefreshAsync(app, userId, all, behind.Freshness, month: "Jun");
        ExpectChanged(otherCycle, [RefreshSliceNames.Core], "Another cycle was asked for");

        await ExecuteAsync(connection, """
            INSERT INTO "FxRateBars" ("Provider", "BaseCurrency", "QuoteCurrency", "MarketDate", "Rate", "FetchedAt")
            VALUES ($1, 'USD', 'MYR', '2026-07-10', 4.2, now())
            """, "freshness-check");
        ExpectChanged(await RefreshAsync(app, userId, all, behind.Freshness), [RefreshSliceNames.Investments], "Only prices moved");

        foreach (var unusable in new[] { "", "nonsense", "1.2.3", behind.Freshness!.Replace(".2", ".1"), $"9{behind.Freshness}" })
        {
            var fallback = await RefreshAsync(app, userId, all, unusable);
            ExpectChanged(fallback, RefreshSliceNames.All, $"'{unusable}' cannot be compared");
        }
    }

    private static void ExpectChanged(BootstrapRefreshResponse response, IEnumerable<string> expected, string reason)
    {
        var actual = response.Changed ?? throw new InvalidOperationException($"{reason}, but nothing was compared.");
        Require(actual.Order().SequenceEqual(expected.Order()),
            $"{reason}, so the changed slices must be [{string.Join(", ", expected)}], not [{string.Join(", ", actual)}].");
    }

    private static async Task<BootstrapRefreshResponse> RefreshAsync(
        WebApplication app,
        string userId,
        string slices,
        string? since = null,
        string? force = null,
        string month = "Jul",
        int year = 2026)
    {
        await using var scope = app.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().SetCurrentUser(userId);
        var controller = ActivatorUtilities.CreateInstance<BootstrapController>(scope.ServiceProvider);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var result = await controller.Refresh(month, year, slices, since, force);
        return (result.Result as OkObjectResult)?.Value as BootstrapRefreshResponse
            ?? throw new InvalidOperationException($"Refreshing {slices} failed: {(result.Result as ObjectResult)?.Value ?? result.Result}");
    }

    private static WebApplication BuildApp(string connectionString, TableRecorder recorder)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            // The app's own settings are copied beside this program, wherever it is started from.
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;
        builder.Services
            .AddApiInfrastructure(builder.Configuration, builder.Environment)
            .AddAiServices(builder.Configuration)
            .AddAuthServices()
            .AddPersistence(builder.Configuration, migrateOnly: true)
            .AddPushServices();
        // The same database without production's retries, so what runs is what is recorded.
        builder.Services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString).AddInterceptors(recorder).Options));
        return builder.Build();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, string parameter)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await command.ExecuteNonQueryAsync();
    }

    private static void Require(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private sealed partial class TableRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<string, byte> _tables = new();
        public IEnumerable<string> Tables => _tables.Keys;
        public void Clear() => _tables.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            foreach (Match match in SourceTable().Matches(command.CommandText)) _tables[match.Groups[1].Value] = 0;
        }

        [GeneratedRegex("""\b(?:FROM|JOIN)\s+"([A-Za-z]+)"\s""")]
        private static partial Regex SourceTable();
    }
}
