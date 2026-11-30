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
            await PerformanceSeed.SeedAsync(context, PerformanceProfile.Small);
        }

        var userId = PerformanceSeed.UserId(PerformanceProfile.Small);
        var transactionId = $"{userId}-account-move";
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
            await ExecuteAsync(connection, """UPDATE "LedgerAccounts" SET "Name" = 'Renamed on phone' WHERE "UserId" = $1""", userId);
            await batch.CommitAsync();
        }
        await ExpectAsync(connection, userId, seeded + 1, "One committed transaction must bump the revision exactly once.");

        await using (var rolledBack = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, """UPDATE "Transactions" SET "Description" = 'Abandoned' WHERE "Id" = $1""", transactionId);
            await rolledBack.RollbackAsync();
        }
        await ExpectAsync(connection, userId, seeded + 1, "A rolled-back write must not bump the revision.");

        await ExecuteAsync(connection, """UPDATE "FinancialSettings" SET "TargetStabilityFund" = "TargetStabilityFund" + 1 WHERE "UserId" = $1""", userId);
        await ExpectAsync(connection, userId, seeded + 2, "A shared setting change must bump the revision.");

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

        await using (var context = new AppDbContext(options))
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    private static async Task ExpectAsync(NpgsqlConnection connection, string userId, long expected, string failure)
    {
        var actual = await RevisionAsync(connection, userId);
        if (actual != expected)
            throw new InvalidOperationException($"{failure} Expected revision {expected}, found {actual?.ToString() ?? "none"}.");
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
