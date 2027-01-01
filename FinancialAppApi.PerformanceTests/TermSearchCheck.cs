using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The every-cycle word search is served by an index on an expression, which PostgreSQL uses only
/// while the query spells that expression the same way. Nothing fails when the two drift apart, the
/// search just reads every row again, so the real plan is checked here, on a migrated database.
/// </summary>
internal static class TermSearchCheck
{
    // Given the migrated database: the benchmark's own is created from the model, which knows
    // nothing of this index.
    internal static async Task VerifyAsync(DbContextOptions<AppDbContext> options)
    {
        await using var context = new AppDbContext(options);

        const string userId = "term-search";
        context.SetCurrentUser(userId);
        context.AppUsers.Add(new AppUser { Id = userId, Username = userId, PasswordHash = "performance-only" });
        await context.SaveChangesAsync();
        const string accountId = $"{userId}-essentials";
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = accountId, UserId = userId, Name = "Essentials account", Bucket = "Essentials", Kind = LedgerAccountKind.Bank,
        });
        await context.SaveChangesAsync();
        context.Transactions.AddRange(new[] { "Caf\u00e9 Rio", "A\u00e7a\u00ed bowl", "Grab ride" }
            .Select((description, index) => new Transaction
            {
                Id = $"{userId}-{index}",
                UserId = userId,
                Date = new DateTime(2026, 1, 8, 0, 0, 0, DateTimeKind.Utc),
                Description = description,
                Category = "Food",
                LedgerCategory = "Essentials",
                Amount = -12.5m,
                AccountId = accountId,
            }));
        await context.SaveChangesAsync();

        // Sequential scans are ruled out because a table this small is always read whole.
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET enable_seqscan = off");

        foreach (var (search, expected) in new[]
        {
            ("cafe", "Caf\u00e9 Rio"), ("ACAI bowl", "A\u00e7a\u00ed bowl"), ("grab jan 12.50", "Grab ride"),
        })
        {
            var found = await TransactionTermSearch.Apply(context.Transactions.AsNoTracking(), true, search, true)
                .Select(row => row.Description).ToListAsync();
            if (!found.SequenceEqual([expected]))
                throw new InvalidOperationException($"Searching every cycle for \"{search}\" found: {string.Join(", ", found)}.");
        }

        // Without the owner's own index to choose, the word is all there is to go by.
        var everyone = TransactionTermSearch.Apply(
            context.Transactions.IgnoreQueryFilters().AsNoTracking(), true, "cafe", true);
        await using var command = everyone.CreateDbCommand();
        command.CommandText = "EXPLAIN " + command.CommandText;
        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
        }
        if (!plan.Any(line => line.Contains("IX_Transactions_TermSearch_trgm", StringComparison.Ordinal)))
            throw new InvalidOperationException("The every-cycle search does not use its index:\n" + string.Join("\n", plan));
    }
}
