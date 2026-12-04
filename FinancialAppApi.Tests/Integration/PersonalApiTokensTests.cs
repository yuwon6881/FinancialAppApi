using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests.Integration;

public sealed class PersonalApiTokensTests : IntegrationTestBase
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
        Assert.Equal(HttpStatusCode.Forbidden, (await writeToken.DeleteAsync(transactions + "/" + dividend.id)).StatusCode);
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
    public async Task SpecIsPublic_AndTokenCreationRequiresPassword()
    {
        using var owner = await CreateSignedInClientAsync();
        using var anonymous = CreateClient();
        var spec = await anonymous.GetFromJsonAsync<JsonElement>("/api/personal-api/openapi.json");
        Assert.True(spec.GetProperty("paths").GetProperty("/api/investments/transactions").TryGetProperty("post", out _));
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
