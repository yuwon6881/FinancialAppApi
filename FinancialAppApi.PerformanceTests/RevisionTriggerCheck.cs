using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

/// <summary>
/// The ordinary suite runs on EF InMemory, which cannot execute the raw-SQL revision trigger in
/// <c>AddFinancialDataRevisions</c>. This applies every migration to a disposable PostgreSQL
/// database and checks what bumps the cross-device revision and what must not.
/// </summary>
internal static class RevisionTriggerCheck
{
    internal static async Task VerifyAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.Database += "_migrations";
        var migratedConnection = builder.ConnectionString;
        PerformanceConnectionGuard.Validate(migratedConnection);

        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(migratedConnection).Options;
        await using (var context = new AppDbContext(options))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.MigrateAsync();
        }

        const string userId = "revision-owner";
        const string transactionId = "revision-owner-move";
        await SeedAsync(options, userId, transactionId);
        await using var connection = new NpgsqlConnection(migratedConnection);
        await connection.OpenAsync();

        var seeded = await RevisionAsync(connection, userId)
            ?? throw new InvalidOperationException("Seeding financial data did not create a revision.");

        await ExecuteAsync(connection, """UPDATE "FinancialSettings" SET "SelectedMonth" = 'Aug', "LastSummaryCycleSeen" = 'viewed' WHERE "UserId" = $1""", userId);
        await ExpectAsync(connection, userId, seeded, "Viewing another cycle on one device must not refresh the others.");

        await ExecuteAsync(connection, """UPDATE "Transactions" SET "Description" = "Description" WHERE "Id" = $1""", transactionId);
        await ExpectAsync(connection, userId, seeded, "A write that changes nothing must not bump the revision.");

        await using (var batch = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, """UPDATE "Transactions" SET "Description" = 'Edited on phone' WHERE "Id" = $1""", transactionId);
            await ExecuteAsync(connection, """UPDATE "LedgerAccounts" SET "Name" = "Name" || ' (phone)' WHERE "UserId" = $1""", userId);
            await batch.CommitAsync();
        }
        await ExpectAsync(connection, userId, seeded + 1, "One committed transaction must bump the revision exactly once.");
        await ExpectTableAsync(connection, userId, "Transactions", seeded + 1, "Every table the transaction changed must carry its revision.");
        await ExpectTableAsync(connection, userId, "LedgerAccounts", seeded + 1, "Every table the transaction changed must carry its revision.");

        await using (var rolledBack = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, """UPDATE "Transactions" SET "Description" = 'Abandoned' WHERE "Id" = $1""", transactionId);
            await rolledBack.RollbackAsync();
        }
        await ExpectAsync(connection, userId, seeded + 1, "A rolled-back write must not bump the revision.");

        await ExecuteAsync(connection, """UPDATE "FinancialSettings" SET "TargetStabilityFund" = "TargetStabilityFund" + 1 WHERE "UserId" = $1""", userId);
        await ExpectAsync(connection, userId, seeded + 2, "A shared setting change must bump the revision.");
        await ExpectTableAsync(connection, userId, "FinancialSettings", seeded + 2, "The changed table must carry the new revision.");
        await ExpectTableAsync(connection, userId, "Transactions", seeded + 1, "An untouched table must keep its own revision.");

        const string departingUser = "revision-departing";
        await using (var context = new AppDbContext(options))
        {
            context.SetCurrentUser(departingUser);
            context.AppUsers.Add(new AppUser { Id = departingUser, Username = departingUser, PasswordHash = "performance-only" });
            context.TransactionCategories.Add(new TransactionCategory
            {
                Id = $"{departingUser}-category", UserId = departingUser, Name = "Food", Type = CategoryFlowType.Both,
            });
            await context.SaveChangesAsync();
        }
        if (await RevisionAsync(connection, departingUser) is null)
            throw new InvalidOperationException("A new account's first financial write did not create its revision.");
        // Deleting the account cascades its rows; their deferred triggers must not resurrect it.
        await ExecuteAsync(connection, """DELETE FROM "AppUsers" WHERE "Id" = $1""", departingUser);
        if (await RevisionAsync(connection, departingUser) is not null)
            throw new InvalidOperationException("Deleting an account left its revision behind.");
        await ExpectAsync(connection, userId, seeded + 2, "Another account's writes must not bump this revision.");

        await FreshnessCheck.VerifyChangesAsync(migratedConnection, userId);

        await TermSearchCheck.VerifyAsync(options);

        await VaultDocumentCheck.VerifyAsync(options);

        await using (var context = new AppDbContext(options))
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    // Migrations add composite foreign keys the EF model does not describe, so EF cannot order a
    // single large insert batch for them. Save parents before the rows that reference them.
    private static async Task SeedAsync(DbContextOptions<AppDbContext> options, string userId, string transactionId)
    {
        await using var context = new AppDbContext(options);
        context.SetCurrentUser(userId);
        context.AppUsers.Add(new AppUser { Id = userId, Username = userId, PasswordHash = "performance-only" });
        await context.SaveChangesAsync();

        context.FinancialSettings.Add(new FinancialSetting
        {
            UserId = userId, TargetStabilityFund = 10_000, SelectedMonth = "Jul", SelectedYear = 2026,
            EssentialsAlloc = .5m, GrowthAlloc = .25m, StabilityAlloc = .15m, RewardsAlloc = .1m,
            CycleDay = 28, HideSensitive = false, Currency = "USD", CategoryLimitAlertsEnabled = false,
        });
        context.LedgerAccounts.AddRange(
            new LedgerAccount { Id = $"{userId}-essentials", UserId = userId, Name = "Essentials account", Bucket = "Essentials", Kind = LedgerAccountKind.Bank },
            new LedgerAccount { Id = $"{userId}-growth", UserId = userId, Name = "Growth account", Bucket = "Growth", Kind = LedgerAccountKind.Bank });
        await context.SaveChangesAsync();

        var date = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc);
        context.Transactions.Add(new Transaction
        {
            Id = transactionId, UserId = userId, Date = date, PostedAt = date.AddHours(8),
            Description = "Revision account move", Category = "Transfer", LedgerCategory = "AccountMove", Amount = 25,
            AccountId = $"{userId}-essentials", CounterAccountId = $"{userId}-growth",
            StabilityReloadIntent = StabilityReloadIntent.Unanswered,
        });
        await context.SaveChangesAsync();
    }

    private static async Task ExpectAsync(NpgsqlConnection connection, string userId, long expected, string failure)
    {
        var actual = await RevisionAsync(connection, userId);
        if (actual != expected)
            throw new InvalidOperationException($"{failure} Expected revision {expected}, found {actual?.ToString() ?? "none"}.");
    }

    private static async Task ExpectTableAsync(
        NpgsqlConnection connection, string userId, string table, long expected, string failure)
    {
        await using var command = new NpgsqlCommand(
            """SELECT "Revision" FROM "FinancialDataTableRevisions" WHERE "UserId" = $1 AND "TableName" = $2""", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        var actual = await command.ExecuteScalarAsync() as long?;
        if (actual != expected)
            throw new InvalidOperationException($"{failure} Expected {table} at {expected}, found {actual?.ToString() ?? "none"}.");
    }

    private static async Task<long?> RevisionAsync(NpgsqlConnection connection, string userId)
    {
        await using var command = new NpgsqlCommand("""SELECT "Revision" FROM "FinancialDataRevisions" WHERE "UserId" = $1""", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        return await command.ExecuteScalarAsync() as long?;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, string parameter)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await command.ExecuteNonQueryAsync();
    }
}
