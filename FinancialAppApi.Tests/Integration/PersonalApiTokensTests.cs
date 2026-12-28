using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests.Integration;

public sealed class PersonalApiTokensTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    [Fact]
    public async Task InvestmentPermission_AllowsDividendAndTrade_AndRevocationTakesEffect()
    {
        const string path = "/api/personal-api-tokens";
        const string transactions = "/api/investments/transactions";
        using var owner = await CreateSignedInClientAsync();
        var accountId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        await Factory.WithDbContextAsync(async db =>
        {
            db.InvestmentAccounts.Add(new InvestmentAccount { Id = accountId, Name = "Broker", BaseCurrency = "USD" });
            db.InvestmentInstruments.Add(new InvestmentInstrument { Id = instrumentId, Symbol = "EXAMPLE", Name = "Example", Currency = "USD", IsCustom = true });
            await db.SaveChangesAsync();
        });

        using var readOnly = CreateAuthenticatedClient((await CreateToken(owner, false)).GetProperty("secret").GetString()!);
        using var writeToken = CreateAuthenticatedClient((await CreateToken(owner, true)).GetProperty("secret").GetString()!);
        var tokens = await owner.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(2, tokens.GetArrayLength());
        Assert.All(tokens.EnumerateArray(), token => Assert.False(token.TryGetProperty("secret", out _)));
        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync("/api/investments/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.GetAsync(path)).StatusCode);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var deposit = new { id = Guid.NewGuid(), accountId, currency = "USD", type = "Deposit", amount = 100m, date = today.AddDays(-2) };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync("/api/investments/cash-flows", deposit)).StatusCode);
        var trade = new { id = Guid.NewGuid(), accountId, instrumentId, type = "Buy", tradeDate = today.AddDays(-1), units = 2m, unitPrice = 10m, fees = 0m, taxes = 0m };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(transactions, trade)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PostAsJsonAsync(transactions,
            new { trade.id, trade.accountId, trade.instrumentId, trade.type, trade.tradeDate, trade.units, trade.unitPrice, trade.fees, trade.taxes, cashAmount = -5m })).StatusCode);
        var dividend = new { id = Guid.NewGuid(), accountId, instrumentId, type = "Dividend", tradeDate = today, cashAmount = 50m, fees = 0m, taxes = 5m };
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync(transactions, dividend)).StatusCode);
        var created = await writeToken.PostAsJsonAsync(transactions, dividend);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await writeToken.PostAsJsonAsync(transactions, dividend)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await writeToken.PostAsJsonAsync(transactions, dividend with { cashAmount = 51m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PostAsJsonAsync(transactions, trade with { id = Guid.Empty })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync(transactions + "/" + dividend.id)).StatusCode);
        var sell = trade with { id = Guid.NewGuid(), type = "Sell", tradeDate = today, units = 1m };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(transactions, sell)).StatusCode);
        var fee = dividend with { id = Guid.NewGuid(), type = "FeeTax", cashAmount = 0m, taxes = 1m };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(transactions, fee)).StatusCode);
        var conversion = new { id = Guid.NewGuid(), accountId, currency = "USD", toCurrency = "MYR", type = "Conversion", amount = 10m, toAmount = 40m, date = today };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync("/api/investments/cash-flows", conversion)).StatusCode);
        await Factory.WithDbContextAsync(async db => Assert.Equal(4, await db.InvestmentTransactions.CountAsync()));
        using var specClient = CreateClient();
        var spec = await specClient.GetFromJsonAsync<JsonElement>("/api/personal-api/openapi.json");
        Assert.True(Uri.TryCreate(spec.GetProperty("servers")[0].GetProperty("url").GetString(), UriKind.Absolute, out _));
        foreach (var route in spec.GetProperty("paths").EnumerateObject())
        {
            if (!route.Value.TryGetProperty("get", out _)) continue;
            // A lookup spends shared market-data quota, so it needs the permission to add what it finds.
            if (route.Name == "/api/investments/instruments/search") continue;
            var pathValue = route.Name.Replace("{id}", route.Name.StartsWith("/api/investments/", StringComparison.Ordinal)
                ? instrumentId.ToString() : Guid.Empty.ToString());
            using var result = await readOnly.GetAsync(pathValue);
            var missingResource = route.Name is "/api/transactions/{id}" or "/api/loans/{id}/schedule";
            Assert.True(result.IsSuccessStatusCode || (missingResource && result.StatusCode == HttpStatusCode.NotFound),
                pathValue + " returned " + result.StatusCode + ": " + await result.Content.ReadAsStringAsync());
        }
        var agentWallet = await readOnly.GetFromJsonAsync<JsonElement>("/api/financial/wallet-balance");
        var browserWallet = await owner.GetFromJsonAsync<JsonElement>("/api/financial/wallet-balance");
        Assert.Matches(@"^-?\d+\.\d{2}$", agentWallet.GetProperty("totalBalance").GetString()!);
        Assert.NotEqual(agentWallet.GetProperty("totalBalance").GetString(), browserWallet.GetProperty("totalBalance").GetString());
        Assert.Equal(HttpStatusCode.OK, (await readOnly.PostAsJsonAsync("/api/forecast/cash-flow", new { })).StatusCode);

        using var otherOwner = CreateAuthenticatedClient(await SeedUserAndSessionAsync("bob", seedCategories: false));
        using var otherAgent = CreateAuthenticatedClient((await CreateToken(otherOwner, true)).GetProperty("secret").GetString()!);
        var bobAccounts = await otherAgent.GetFromJsonAsync<JsonElement>("/api/investments/accounts");
        Assert.Equal(0, bobAccounts.GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await otherAgent.PostAsJsonAsync(transactions, trade with { id = Guid.NewGuid() })).StatusCode);
        var writer = tokens.EnumerateArray().Single(token => token.GetProperty("canAddInvestmentActivity").GetBoolean());
        var tokenPath = path + "/" + writer.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await otherOwner.DeleteAsync(tokenPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(tokenPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await writeToken.GetAsync("/api/investments/accounts")).StatusCode);
    }

    [Fact]
    public async Task InvestmentPermission_CorrectsAndDeletesOwnActivity_ThroughTheAppsRules()
    {
        const string transactions = "/api/investments/transactions";
        const string cashFlows = "/api/investments/cash-flows";
        using var owner = await CreateSignedInClientAsync();
        var accountId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        await Factory.WithDbContextAsync(async db =>
        {
            db.InvestmentAccounts.Add(new InvestmentAccount { Id = accountId, Name = "Broker", BaseCurrency = "USD" });
            db.InvestmentInstruments.Add(new InvestmentInstrument { Id = instrumentId, Symbol = "EXAMPLE", Name = "Example", Currency = "USD", IsCustom = true });
            await db.SaveChangesAsync();
        });
        using var readOnly = CreateAuthenticatedClient((await CreateToken(owner, false)).GetProperty("secret").GetString()!);
        var writer = await CreateToken(owner, true);
        using var writeToken = CreateAuthenticatedClient(writer.GetProperty("secret").GetString()!);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var deposit = new { id = Guid.NewGuid(), accountId, currency = "USD", type = "Deposit", amount = 100m, date = today.AddDays(-3) };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(cashFlows, deposit)).StatusCode);
        var buy = new { id = Guid.NewGuid(), accountId, instrumentId, type = "Buy", tradeDate = today.AddDays(-2), units = 2m, unitPrice = 10m, fees = 0m, taxes = 0m };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(transactions, buy)).StatusCode);
        var sell = buy with { id = Guid.NewGuid(), type = "Sell", tradeDate = today.AddDays(-1), units = 1m };
        Assert.Equal(HttpStatusCode.Created, (await writeToken.PostAsJsonAsync(transactions, sell)).StatusCode);
        // Activity the owner recorded in the app is the same owner's activity, so the token may correct it.
        var conversion = new { accountId, currency = "USD", toCurrency = "MYR", type = "Conversion", amount = 10m, toAmount = 40m, date = today };
        var converted = await owner.PostAsJsonAsync(cashFlows, conversion);
        Assert.Equal(HttpStatusCode.Created, converted.StatusCode);
        var conversionId = (await converted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        // Without the permission, a token stays read-only on every correction route.
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { units = 3m })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync($"{transactions}/{buy.id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PutAsJsonAsync($"{cashFlows}/{deposit.id}", deposit with { amount = 150m })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync($"{cashFlows}/{deposit.id}")).StatusCode);
        // Undo restores stay app-only, even for a writing token.
        Assert.Equal(HttpStatusCode.Forbidden, (await writeToken.PostAsJsonAsync($"{transactions}/restore", new { transactions = Array.Empty<object>() })).StatusCode);

        // Invalid corrections fail the same validation the app applies, and the agent's positive-figure rule for adds.
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { type = "Split" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}",
            new { buy.accountId, buy.instrumentId, buy.type, buy.tradeDate, buy.units, buy.unitPrice, cashAmount = 50m, buy.fees, buy.taxes })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}",
            new { buy.accountId, buy.instrumentId, buy.type, buy.tradeDate, buy.units, buy.unitPrice, cashAmount = -5m, buy.fees, buy.taxes })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PutAsJsonAsync($"{transactions}/{sell.id}", sell with { units = 5m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writeToken.PutAsJsonAsync($"{cashFlows}/{deposit.id}", deposit with { amount = -1m })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await writeToken.DeleteAsync($"{transactions}/{buy.id}")).StatusCode);
        Assert.Equal(1m, await HeldUnits(readOnly, instrumentId));

        // Corrections are idempotent like the app's edits, and reporting follows them.
        Assert.Equal(HttpStatusCode.NoContent, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { units = 3m })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { units = 3m })).StatusCode);
        Assert.Equal(2m, await HeldUnits(readOnly, instrumentId));
        Assert.Equal(HttpStatusCode.OK, (await writeToken.PutAsJsonAsync($"{cashFlows}/{deposit.id}", deposit with { amount = 150m })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writeToken.PutAsJsonAsync($"{cashFlows}/{conversionId}", conversion with { toAmount = 41m })).StatusCode);

        // Another owner's token cannot change or delete this owner's activity, and learns nothing about it.
        using var otherOwner = CreateAuthenticatedClient(await SeedUserAndSessionAsync("bob", seedCategories: false));
        using var otherAgent = CreateAuthenticatedClient((await CreateToken(otherOwner, true)).GetProperty("secret").GetString()!);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAgent.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { units = 9m })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAgent.DeleteAsync($"{transactions}/{sell.id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAgent.PutAsJsonAsync($"{cashFlows}/{deposit.id}", deposit with { amount = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAgent.DeleteAsync($"{cashFlows}/{conversionId}")).StatusCode);

        // Deleting follows the app: the snapshot is returned once, then the activity is gone.
        Assert.Equal(HttpStatusCode.OK, (await writeToken.DeleteAsync($"{transactions}/{sell.id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writeToken.DeleteAsync($"{transactions}/{sell.id}")).StatusCode);
        Assert.Equal(3m, await HeldUnits(readOnly, instrumentId));
        Assert.Equal(HttpStatusCode.OK, (await writeToken.DeleteAsync($"{cashFlows}/{conversionId}")).StatusCode);
        await Factory.WithDbContextAsync(async db =>
        {
            var stored = await db.InvestmentTransactions.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(buy.id, stored.Id);
            Assert.Equal(3m, stored.Units);
            var flow = await db.InvestmentCashFlows.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(150m, flow.Amount);
        });

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync("/api/personal-api-tokens/" + writer.GetProperty("id").GetGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await writeToken.PutAsJsonAsync($"{transactions}/{buy.id}", buy with { units = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await writeToken.DeleteAsync($"{transactions}/{buy.id}")).StatusCode);
    }

    private static async Task<decimal> HeldUnits(HttpClient client, Guid instrumentId)
    {
        var portfolio = await client.GetFromJsonAsync<JsonElement>("/api/investments/portfolio");
        return portfolio.GetProperty("holdings").EnumerateArray()
            .Where(holding => holding.GetProperty("instrumentId").GetGuid() == instrumentId)
            .Sum(holding => holding.GetProperty("units") is { ValueKind: JsonValueKind.String } text
                ? decimal.Parse(text.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                : holding.GetProperty("units").GetDecimal());
    }

    [Fact]
    public async Task SpecIsPublic_AndTokenCreationRequiresPassword()
    {
        using var owner = await CreateSignedInClientAsync();
        using var anonymous = CreateClient();
        var spec = await anonymous.GetFromJsonAsync<JsonElement>("/api/personal-api/openapi.json");
        Assert.True(spec.GetProperty("paths").GetProperty("/api/investments/transactions").TryGetProperty("post", out _));
        foreach (var activity in new[] { "/api/investments/transactions/{id}", "/api/investments/cash-flows/{id}" })
        {
            Assert.True(spec.GetProperty("paths").GetProperty(activity).TryGetProperty("put", out _));
            Assert.True(spec.GetProperty("paths").GetProperty(activity).TryGetProperty("delete", out _));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/personal-api-tokens",
            new { name = "Muse", expiresInDays = 90, password = "wrong" })).StatusCode);
    }

    [Fact]
    public async Task ExpiredTokensAndCreationLimitsAreEnforced()
    {
        const string management = "/api/personal-api-tokens";
        using var owner = await CreateSignedInClientAsync();
        var expiry = DateTime.UtcNow;
        var expiredSecret = "fin_pat_" + new string('a', 64);
        await Factory.WithDbContextAsync(async db =>
        {
            for (var index = 0; index < 20; index++)
            {
                db.PersonalApiTokens.Add(new PersonalApiToken
                {
                    Id = Guid.NewGuid(), Name = "Client " + index, Hash = index.ToString(),
                    CreatedAt = expiry.AddDays(-1)
                });
            }
            db.PersonalApiTokens.Add(new PersonalApiToken
            {
                Id = Guid.NewGuid(), Name = "Old", Hash = Filters.AllowPersonalApiTokenAttribute.Hash(expiredSecret),
                CreatedAt = expiry.AddDays(-1), ExpiresAt = expiry
            });
            await db.SaveChangesAsync();
        });
        using var expired = CreateAuthenticatedClient(expiredSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await expired.GetAsync("/api/investments/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await expired.GetAsync(management)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(management,
            new { name = "New", expiresInDays = 4, password = "Password123!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(management,
            new { name = "New", expiresInDays = 90, password = "Password123!" })).StatusCode);
        var listed = await owner.GetFromJsonAsync<JsonElement>(management);
        Assert.Equal(20, listed.GetArrayLength());
    }

    private static async Task<JsonElement> CreateToken(HttpClient owner, bool canAddInvestmentActivity)
    {
        var response = await owner.PostAsJsonAsync("/api/personal-api-tokens",
            new { name = canAddInvestmentActivity ? "Muse investment" : "Muse read", expiresInDays = 90, password = "Password123!", canAddInvestmentActivity });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.DoesNotContain("public", response.Headers.CacheControl?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
