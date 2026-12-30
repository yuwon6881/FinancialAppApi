using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests.Integration;

/// <summary>
/// An edit carries the record as the device had it. These check, on the real JSON, that the copy
/// decides what another device's change keeps, and that a poor copy never refuses the edit itself.
/// </summary>
public class StaleEditIntegrationTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static object Entry(string description, decimal amount, string category = "Food", object? seen = null) => new
    {
        id = "tx-1",
        date = "2026-06-15",
        description,
        category,
        ledgerCategory = "Essentials",
        accountId = AccountIdFor("Essentials"),
        amount = ObfuscationHelper.Obfuscate(amount),
        seen,
    };

    [Fact]
    public async Task ALedgerEditFromAPhoneThatWasOffline_KeepsTheAmountCorrectedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        await ReadAsync(await client.PostAsJsonAsync("/api/transactions", Entry("Lunch", -12m)), HttpStatusCode.Created);
        await ReadAsync(await client.PutAsJsonAsync("/api/transactions/tx-1", Entry("Lunch", -21m)), HttpStatusCode.NoContent);

        await ReadAsync(await client.PutAsJsonAsync("/api/transactions/tx-1",
            Entry("Lunch with Mei", -12m, seen: Entry("Lunch", -12m))), HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var entry = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("Lunch with Mei", entry.GetProperty("description").GetString());
        Assert.Equal(-21m, ObfuscationHelper.Deobfuscate(entry.GetProperty("amount").GetString()!));
    }

    [Fact]
    public async Task ACopyWithBlanks_DoesNotRefuseTheEdit()
    {
        var client = await CreateSignedInClientAsync();
        var created = await ReadAsync(await client.PostAsJsonAsync("/api/wishlist", new
        {
            name = "Camera",
            price = ObfuscationHelper.Obfuscate(900m),
            priority = "Medium",
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt32();

        await ReadAsync(await client.PutAsJsonAsync($"/api/wishlist/{id}", new
        {
            id,
            name = "Camera and lens",
            price = ObfuscationHelper.Obfuscate(1_200m),
            priority = "High",
            seen = new { id, name = (string?)null, priority = (string?)null },
        }), HttpStatusCode.OK);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/wishlist");
        var reward = Assert.Single(list.EnumerateArray());
        Assert.Equal("Camera and lens", reward.GetProperty("name").GetString());
        Assert.Equal("High", reward.GetProperty("priority").GetString());
    }

    [Fact]
    public async Task ATradeMovedToAnotherDayOffline_KeepsTheFiguresCorrectedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        var (accountId, instrumentId) = (Guid.NewGuid(), Guid.NewGuid());
        await Factory.WithDbContextAsync(async db =>
        {
            db.InvestmentAccounts.Add(new InvestmentAccount { Id = accountId, Name = "Broker", BaseCurrency = "MYR" });
            db.InvestmentInstruments.Add(new InvestmentInstrument { Id = instrumentId, Symbol = "FUND", Name = "Fund", Currency = "MYR", IsCustom = true });
            await db.SaveChangesAsync();
        });
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var buy = new { id = Guid.NewGuid(), accountId, instrumentId, type = "Buy", tradeDate = day, units = 100m, unitPrice = 0.49m, cashAmount = 49m, fees = 1m, taxes = 0m };
        const string trades = "/api/investments/transactions";
        await ReadAsync(await client.PostAsJsonAsync(trades, buy), HttpStatusCode.Created);
        await ReadAsync(await client.PutAsJsonAsync($"{trades}/{buy.id}", buy with { unitPrice = 0.485m, cashAmount = 48.5m }), HttpStatusCode.NoContent);

        await ReadAsync(await client.PutAsJsonAsync($"{trades}/{buy.id}", new
        {
            buy.id, accountId, instrumentId, buy.type, tradeDate = day.AddDays(1), buy.units, buy.unitPrice, buy.cashAmount, buy.fees, buy.taxes, seen = buy,
        }), HttpStatusCode.NoContent);

        await Factory.WithDbContextAsync(async db =>
        {
            var saved = Assert.Single(db.InvestmentTransactions.IgnoreQueryFilters().ToList());
            Assert.Equal((day.AddDays(1), 0.485m, 48.5m), (saved.TradeDate, saved.UnitPrice!.Value, saved.CashAmount!.Value));
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ACashMovementMovedToAnotherDayOffline_KeepsTheAmountCorrectedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        var accountId = Guid.NewGuid();
        await Factory.WithDbContextAsync(async db =>
        {
            db.InvestmentAccounts.Add(new InvestmentAccount { Id = accountId, Name = "Broker", BaseCurrency = "MYR" });
            await db.SaveChangesAsync();
        });
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var deposit = new { id = Guid.NewGuid(), accountId, currency = "MYR", type = "Deposit", amount = 100m, date = day };
        const string flows = "/api/investments/cash-flows";
        await ReadAsync(await client.PostAsJsonAsync(flows, deposit), HttpStatusCode.Created);
        await ReadAsync(await client.PutAsJsonAsync($"{flows}/{deposit.id}", deposit with { amount = 150m }), HttpStatusCode.OK);

        var saved = await ReadAsync(await client.PutAsJsonAsync($"{flows}/{deposit.id}", new
        {
            deposit.id, accountId, deposit.currency, deposit.type, deposit.amount, date = day.AddDays(1), seen = deposit,
        }), HttpStatusCode.OK);

        Assert.Equal(150m, saved.GetProperty("amount").GetDecimal());
        Assert.Equal(day.AddDays(1).ToString("yyyy-MM-dd"), saved.GetProperty("date").GetString());
    }

    [Fact]
    public async Task ACycleDayMovedOffline_KeepsTheCurrencyAndSplitChangedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        static object Settings(int cycleDay, string currency, decimal essentials, decimal growth, object? seen = null) => new
        {
            targetStabilityFund = ObfuscationHelper.Obfuscate(10_000m),
            essentialsAlloc = essentials, growthAlloc = growth, stabilityAlloc = 0.15m, rewardsAlloc = 0.1m,
            cycleDay, currency, stabilityOverflowRedirect = StabilityOverflowRedirectOptions.RewardsOnly, seen,
        };
        const string settings = "/api/financial/settings";
        var before = Settings(28, "USD", 0.5m, 0.25m);
        await ReadAsync(await client.PutAsJsonAsync(settings, before), HttpStatusCode.NoContent);
        await ReadAsync(await client.PutAsJsonAsync(settings, Settings(28, "MYR", 0.55m, 0.2m)), HttpStatusCode.NoContent);

        await ReadAsync(await client.PutAsJsonAsync(settings, Settings(1, "USD", 0.5m, 0.25m, before)), HttpStatusCode.NoContent);

        await Factory.WithDbContextAsync(async db =>
        {
            var saved = Assert.Single(db.FinancialSettings.IgnoreQueryFilters().ToList());
            Assert.Equal((1, "MYR", 0.55m, 0.2m), (saved.CycleDay, saved.Currency, saved.EssentialsAlloc, saved.GrowthAlloc));
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AnAccountRenamedOffline_StaysClosedWhenItWasClosedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        var jar = new { id = "acct-jar", name = "Jar", bucket = "Essentials", kind = "Cash", isArchived = false };
        await ReadAsync(await client.PostAsJsonAsync("/api/accounts", jar), HttpStatusCode.Created);
        await ReadAsync(await client.PutAsJsonAsync("/api/accounts/acct-jar", jar with { isArchived = true }), HttpStatusCode.OK);

        var saved = await ReadAsync(await client.PutAsJsonAsync("/api/accounts/acct-jar",
            new { jar.id, name = "Coin jar", jar.bucket, jar.kind, jar.isArchived, seen = jar }), HttpStatusCode.OK);

        Assert.Equal("Coin jar", saved.GetProperty("name").GetString());
        Assert.True(saved.GetProperty("isArchived").GetBoolean());
    }
}
