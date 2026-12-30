using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests.Integration;

/// <summary>
/// Transaction create/read workflow through the full HTTP stack, including the obfuscated-amount
/// wire contract and client-id idempotency.
/// </summary>
public class TransactionsIntegrationTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    [Fact]
    public async Task PostTransaction_CreatesAndAppearsInList()
    {
        var client = await CreateSignedInClientAsync();

        var dto = new
        {
            date = "2026-06-15",
            description = "Groceries",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-42.50m),
        };

        var create = await client.PostAsJsonAsync("/api/transactions", dto);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var created = await create.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Groceries", created.GetProperty("description").GetString());
        Assert.Equal(-42.50m, ObfuscationHelper.Deobfuscate(created.GetProperty("amount").GetString()!));

        // The transaction is retrievable via the (all=true) paginated listing.
        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var items = list.GetProperty("items");
        Assert.Contains(items.EnumerateArray(),
            t => t.GetProperty("description").GetString() == "Groceries");
    }

    [Fact]
    public async Task PostTransaction_WithUnknownCategory_Returns400()
    {
        var client = await CreateSignedInClientAsync();

        var dto = new
        {
            date = "2026-06-15",
            description = "Mystery",
            category = "NoSuchCategory",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-10m),
        };

        var create = await client.PostAsJsonAsync("/api/transactions", dto);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
    }

    [Fact]
    public async Task PostTransaction_WithBadDate_Returns400()
    {
        var client = await CreateSignedInClientAsync();

        var dto = new
        {
            date = "06/15/2026",
            description = "Bad date",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-10m),
        };

        var create = await client.PostAsJsonAsync("/api/transactions", dto);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
    }

    [Fact]
    public async Task PostTransaction_WithSameClientId_IsIdempotent()
    {
        var client = await CreateSignedInClientAsync();
        var id = "tx-client-supplied-1";
        var dto = new
        {
            id,
            date = "2026-06-15",
            description = "Coffee",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-4m),
        };

        var first = await client.PostAsJsonAsync("/api/transactions", dto);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // Re-POSTing the same id dedupes: 200 (not 201) and no duplicate row.
        var second = await client.PostAsJsonAsync("/api/transactions", dto);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var matches = list.GetProperty("items").EnumerateArray()
            .Count(t => t.GetProperty("id").GetString() == id);
        Assert.Equal(1, matches);
    }

    [Fact]
    public async Task GetTransaction_UnknownId_Returns404()
    {
        var client = await CreateSignedInClientAsync();

        var response = await client.GetAsync("/api/transactions/tx-does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DeleteTransaction_RemovesIt()
    {
        var client = await CreateSignedInClientAsync();
        var dto = new
        {
            id = "tx-to-delete",
            date = "2026-06-15",
            description = "Temp",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-1m),
        };
        await client.PostAsJsonAsync("/api/transactions", dto);

        var delete = await client.DeleteAsync("/api/transactions/tx-to-delete");
        Assert.True(delete.IsSuccessStatusCode);

        var get = await client.GetAsync("/api/transactions/tx-to-delete");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [Fact]
    public async Task BulkDeleteAndRestoreTransactions_IsIdempotentAndReturnsSnapshots()
    {
        var client = await CreateSignedInClientAsync();
        var ids = new[] { "tx-bulk-a", "tx-bulk-b" };
        foreach (var id in ids)
        {
            var create = await client.PostAsJsonAsync("/api/transactions", new
            {
                id,
                date = "2026-06-15",
                description = id,
                category = "Food",
                ledgerCategory = "Essentials",
                accountId = AccountIdFor("Essentials"),
                amount = ObfuscationHelper.Obfuscate(-1m),
            });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        }

        var delete = await client.PostAsJsonAsync("/api/transactions/bulk-delete", new { ids = new[] { ids[0], ids[0], ids[1] } });
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var deletedBody = await delete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, deletedBody.GetProperty("deleted").GetArrayLength());

        var retry = await client.PostAsJsonAsync("/api/transactions/bulk-delete", new { ids });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(0, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deleted").GetArrayLength());

        var restore = await client.PostAsJsonAsync(
            "/api/transactions/bulk-restore",
            new { transactions = deletedBody.GetProperty("deleted").EnumerateArray().ToArray() });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var restoredIds = list.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToHashSet();
        Assert.Contains(ids[0], restoredIds);
        Assert.Contains(ids[1], restoredIds);
    }

    [Fact]
    public async Task DeletedSalary_ComesBackIntoTheAccountsItWasPaidInto()
    {
        var client = await CreateSignedInClientAsync();
        await Factory.WithDbContextAsync(async db =>
        {
            db.FinancialSettings.RemoveRange(db.FinancialSettings);
            db.FinancialSettings.Add(new FinancialSetting
            {
                EssentialsAlloc = 0.50m, GrowthAlloc = 0.25m, StabilityAlloc = 0.15m, RewardsAlloc = 0.10m, CycleDay = 1,
            });
            await db.SaveChangesAsync();
        });
        var accounts = FinancialConstants.BudgetCategories.ToDictionary(bucket => bucket, bucket => AccountIdFor(bucket));
        var create = await client.PostAsJsonAsync("/api/transactions", new
        {
            id = "salary-undo",
            date = "2026-06-15",
            description = "Salary",
            category = "Food",
            ledgerCategory = "Income",
            amount = ObfuscationHelper.Obfuscate(1000m),
            splitAccountIds = accounts,
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var single = await (await client.DeleteAsync("/api/transactions/salary-undo")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(accounts, SplitAccounts(single));
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/transactions", single)).StatusCode);

        var bulk = await (await client.PostAsJsonAsync("/api/transactions/bulk-delete", new { ids = new[] { "salary-undo" } }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var deleted = bulk.GetProperty("deleted").EnumerateArray().Single();
        Assert.Equal(accounts, SplitAccounts(deleted));
        var restore = await client.PostAsJsonAsync("/api/transactions/bulk-restore", new { transactions = new[] { deleted } });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);

        await Factory.WithDbContextAsync(async db =>
        {
            var legs = await db.Transactions.IgnoreQueryFilters()
                .Where(transaction => transaction.Id.StartsWith("salary-undo-split-"))
                .ToDictionaryAsync(transaction => transaction.Id["salary-undo-split-".Length..], transaction => transaction.AccountId!);
            Assert.Equal(accounts, legs);
        });

        static Dictionary<string, string> SplitAccounts(JsonElement row) =>
            row.GetProperty("splitAccountIds").EnumerateObject()
                .ToDictionary(account => account.Name, account => account.Value.GetString()!);
    }

    [Fact]
    public async Task DeletedBalanceCorrection_ComesBackAsACorrection()
    {
        var client = await CreateSignedInClientAsync();
        await Factory.WithDbContextAsync(async db =>
        {
            db.Transactions.Add(new Transaction
            {
                Id = "correction-undo",
                UserId = db.LedgerAccounts.IgnoreQueryFilters().First(account => account.Id == AccountIdFor("Stability")).UserId,
                Date = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc),
                PostedAt = new DateTime(2026, 6, 15, 4, 0, 0, DateTimeKind.Utc),
                Description = "Account balance adjustment - Savings",
                Category = "Adjustment",
                LedgerCategory = "Stability",
                Amount = -40m,
                AccountId = AccountIdFor("Stability"),
                ExcludeFromAutocomplete = true,
                IsAccountBalanceAdjustment = true,
                StabilityReloadIntent = StabilityReloadIntent.NotRequired,
            });
            await db.SaveChangesAsync();
        });

        var deleted = await (await client.DeleteAsync("/api/transactions/correction-undo")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/transactions", deleted)).StatusCode);

        var restored = await client.GetFromJsonAsync<JsonElement>("/api/transactions/correction-undo");
        Assert.True(restored.GetProperty("isAccountBalanceAdjustment").GetBoolean());
        Assert.True(restored.GetProperty("excludeFromAutocomplete").GetBoolean());
    }

    [Fact]
    public async Task AnOrdinaryEntryCannotCallItselfABalanceCorrection()
    {
        var client = await CreateSignedInClientAsync();
        await client.PostAsJsonAsync("/api/transactions", new
        {
            id = "not-a-correction",
            date = "2026-06-15",
            description = "Lunch",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-12m),
            isAccountBalanceAdjustment = true,
            stabilityReloadIntent = StabilityReloadIntent.NotRequired,
        });

        var saved = await client.GetFromJsonAsync<JsonElement>("/api/transactions/not-a-correction");
        Assert.False(saved.GetProperty("isAccountBalanceAdjustment").GetBoolean());
    }

    [Fact]
    public async Task AuthenticatedUsers_CannotReadOrDeleteEachOthersTransactions()
    {
        var aliceToken = await SeedUserAndSessionAsync("alice");
        var bobToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await Factory.WithDbContextAsync(async db =>
        {
            const string bobUserId = "bob-user";
            db.SetCurrentUser(bobUserId);
            db.AppUsers.Add(new AppUser
            {
                Id = bobUserId,
                Username = "bob",
                PasswordHash = HashPassword("bob", "Password123!")
            });
            DbSeeder.EnsureUserDefaults(db, bobUserId);
            db.UserSessions.Add(new UserSession
            {
                Token = bobToken,
                UserId = bobUserId,
                Username = "bob",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            });
            await db.SaveChangesAsync();
        });

        var alice = CreateAuthenticatedClient(aliceToken);
        var create = await alice.PostAsJsonAsync("/api/transactions", new
        {
            id = "alice-private-transaction",
            date = "2026-06-15",
            description = "Alice only",
            category = "Food",
            ledgerCategory = "Essentials",
            accountId = AccountIdFor("Essentials"),
            amount = ObfuscationHelper.Obfuscate(-12m)
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var bob = CreateAuthenticatedClient(bobToken);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await bob.GetAsync("/api/transactions/alice-private-transaction")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await bob.DeleteAsync("/api/transactions/alice-private-transaction")).StatusCode);

        var bobLedger = await bob.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        Assert.Empty(bobLedger.GetProperty("items").EnumerateArray());
        Assert.Equal(
            HttpStatusCode.OK,
            (await alice.GetAsync("/api/transactions/alice-private-transaction")).StatusCode);
    }

    [Fact]
    public async Task BulkCreateTransactions_CreatesMultipleAndAppearsInList()
    {
        var client = await CreateSignedInClientAsync();

        var request = new
        {
            transactions = new[]
            {
                new
                {
                    id = "tx-bulk-1",
                    date = "2026-06-15",
                    description = "Batch lunch",
                    category = "Food",
                    ledgerCategory = "Essentials",
                    accountId = AccountIdFor("Essentials"),
                    amount = ObfuscationHelper.Obfuscate(-15.50m),
                },
                new
                {
                    id = "tx-bulk-2",
                    date = "2026-06-15",
                    description = "Batch transport",
                    category = "Transport",
                    ledgerCategory = "Essentials",
                    accountId = AccountIdFor("Essentials"),
                    amount = ObfuscationHelper.Obfuscate(-7.20m),
                },
            }
        };

        var response = await client.PostAsJsonAsync("/api/transactions/bulk-create", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var created = body.GetProperty("created");
        Assert.Equal(2, created.GetArrayLength());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var items = list.GetProperty("items");
        Assert.Contains(items.EnumerateArray(),
            t => t.GetProperty("description").GetString() == "Batch lunch");
        Assert.Contains(items.EnumerateArray(),
            t => t.GetProperty("description").GetString() == "Batch transport");
    }

    [Fact]
    public async Task BulkCreateTransactions_EmptyList_Returns400()
    {
        var client = await CreateSignedInClientAsync();

        var request = new
        {
            transactions = Array.Empty<object>()
        };

        var response = await client.PostAsJsonAsync("/api/transactions/bulk-create", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task BulkCreateTransactions_WithInvalidItem_Returns400WithFailedIndex()
    {
        var client = await CreateSignedInClientAsync();

        var request = new
        {
            transactions = new[]
            {
                new
                {
                    id = "tx-bulk-ok",
                    date = "2026-06-15",
                    description = "Valid item",
                    category = "Food",
                    ledgerCategory = "Essentials",
                    accountId = AccountIdFor("Essentials"),
                    amount = ObfuscationHelper.Obfuscate(-10m),
                },
                new
                {
                    id = "tx-bulk-bad",
                    date = "2026-06-15",
                    description = "Invalid category",
                    category = "NoSuchCategoryEver",
                    ledgerCategory = "Essentials",
                    accountId = AccountIdFor("Essentials"),
                    amount = ObfuscationHelper.Obfuscate(-10m),
                },
            }
        };

        var response = await client.PostAsJsonAsync("/api/transactions/bulk-create", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("index").GetInt32());
    }
}
