using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests.Integration;

/// <summary>An agent logging real broker activity end to end: a new fund, awkward fills, late dividends, repeats.</summary>
public sealed class PersonalApiInvestmentLoggingTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    private const string Transactions = "/api/investments/transactions";
    private const string CashFlows = "/api/investments/cash-flows";
    private const string Instruments = "/api/investments/instruments";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private sealed record Trade(Guid Id, Guid AccountId, Guid InstrumentId, string Type, DateOnly TradeDate,
        decimal? Units = null, decimal? UnitPrice = null, decimal? CashAmount = null, decimal Fees = 0, decimal Taxes = 0,
        bool AllowDuplicate = false, decimal? SplitFrom = null, decimal? SplitTo = null);

    [Fact]
    public async Task AgentFindsAndAddsAnInvestment_ThenLogsItsFirstTrade()
    {
        var (owner, agent, reader, accountId, _) = await ArrangeAsync();
        using var _1 = owner; using var _2 = agent; using var _3 = reader;

        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"{Instruments}/search?q=EXAMPLE")).StatusCode);
        var found = await agent.GetFromJsonAsync<JsonElement>($"{Instruments}/search?q=EXAMPLE");
        Assert.Equal("EXAMPLE", found.GetProperty("results")[0].GetProperty("symbol").GetString());

        var fund = new { id = Guid.NewGuid(), symbol = "KLFUND", name = "KL Growth Fund", type = "MutualFund", currency = "MYR", isCustom = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(Instruments, fund)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync(Instruments, fund with { id = Guid.Empty })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Instruments, fund)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsJsonAsync(Instruments, fund)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync(Instruments, fund with { symbol = "OTHER" })).StatusCode);

        // A second save of the same fund would split its history in two, so the agent is handed the saved one.
        var repeated = await agent.PostAsJsonAsync(Instruments, fund with { id = Guid.NewGuid(), symbol = "klfund" });
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal(fund.id, (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("existing").GetProperty("id").GetGuid());

        // Editing and removing saved investments stays with the owner.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PutAsJsonAsync($"{Instruments}/{fund.id}", fund)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.DeleteAsync($"{Instruments}/{fund.id}")).StatusCode);

        var buy = new Trade(Guid.NewGuid(), accountId, fund.id, "Buy", Today, Units: 100m, CashAmount: 105.5m);
        var created = await agent.PostAsJsonAsync(Transactions, buy);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FiguresThatDoNotAgree_AreRefusedWithTheFigureToCheck()
    {
        var (owner, agent, reader, accountId, instrumentId) = await ArrangeAsync();
        using var _1 = owner; using var _2 = agent; using var _3 = reader;
        var buy = new Trade(Guid.NewGuid(), accountId, instrumentId, "Buy", Today, 30m, 10.5m, 320m);

        var refused = await agent.PostAsJsonAsync(Transactions, buy);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var message = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString();
        Assert.Contains("315.00", message);
        Assert.Contains("320.00", message);

        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, buy with { UnitPrice = null })).StatusCode);
    }

    // 10 / 3 never ends. What is checked, returned and stored has to be one number, or selling
    // everything the app says is held gets refused for a sliver that was never stored.
    [Fact]
    public async Task WorkedOutUnits_AreTheUnitsThatCanBeSold()
    {
        var (owner, agent, reader, accountId, instrumentId) = await ArrangeAsync();
        using var _1 = owner; using var _2 = agent; using var _3 = reader;
        var buy = new Trade(Guid.NewGuid(), accountId, instrumentId, "Buy", Today.AddDays(-1), UnitPrice: 3m, CashAmount: 20m);
        var created = await (await agent.PostAsJsonAsync(Transactions, buy)).Content.ReadFromJsonAsync<JsonElement>();
        var units = created.GetProperty("units").GetDecimal();
        Assert.Equal(6.6666666667m, units);

        // A retry of the same request is still the same activity after rounding.
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsJsonAsync(Transactions, buy)).StatusCode);
        var sold = await agent.PostAsJsonAsync(Transactions,
            new Trade(Guid.NewGuid(), accountId, instrumentId, "Sell", Today, Units: units, UnitPrice: 4m));
        Assert.True(sold.StatusCode == HttpStatusCode.Created, await sold.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DividendPaidAfterSellingEverything_IsRecorded_ButNotOneForAFundNeverHeld()
    {
        var (owner, agent, reader, accountId, instrumentId) = await ArrangeAsync();
        using var _1 = owner; using var _2 = agent; using var _3 = reader;
        var dividend = new Trade(Guid.NewGuid(), accountId, instrumentId, "Dividend", Today, CashAmount: 5m);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync(Transactions, dividend)).StatusCode);

        var buy = new Trade(Guid.NewGuid(), accountId, instrumentId, "Buy", Today.AddDays(-3), 10m, 10m);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, buy)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions,
            buy with { Id = Guid.NewGuid(), Type = "Sell", TradeDate = Today.AddDays(-2) })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, dividend)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/investments/portfolio")).StatusCode);
    }

    [Fact]
    public async Task ARepeatUnderANewId_IsHeldBackUntilTheAgentSaysItIsSeparate()
    {
        var (owner, agent, reader, accountId, instrumentId) = await ArrangeAsync();
        using var _1 = owner; using var _2 = agent; using var _3 = reader;
        var buy = new Trade(Guid.NewGuid(), accountId, instrumentId, "Buy", Today, 10m, 10m, Fees: 1m);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, buy)).StatusCode);

        // The contract note repeats the order, this time giving the gross instead of the price and no fee.
        var again = new Trade(Guid.NewGuid(), accountId, instrumentId, "Buy", Today, Units: 10m, CashAmount: 100m);
        var held = await agent.PostAsJsonAsync(Transactions, again);
        Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
        var body = await held.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("possible_duplicate", body.GetProperty("code").GetString());
        Assert.Equal(buy.Id, body.GetProperty("existing").GetProperty("id").GetGuid());
        Assert.Contains("allowDuplicate", body.GetProperty("message").GetString());

        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, again with { TradeDate = Today.AddDays(-1) })).StatusCode);
        var separate = again with { Id = Guid.NewGuid(), AllowDuplicate = true };
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, separate)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsJsonAsync(Transactions, separate)).StatusCode);

        // The owner's own form is never held back: they can see the list they are adding to.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(Transactions, again with { Id = Guid.NewGuid() })).StatusCode);

        var split = new Trade(Guid.NewGuid(), accountId, instrumentId, "Split", Today, SplitFrom: 1m, SplitTo: 2m);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(Transactions, split)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync(Transactions,
            split with { Id = Guid.NewGuid(), SplitFrom = 2m, SplitTo = 4m })).StatusCode);

        var deposit = new { id = Guid.NewGuid(), accountId, currency = "USD", type = "Deposit", amount = 500m, date = Today, allowDuplicate = false };
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(CashFlows, deposit)).StatusCode);
        var repeatedDeposit = await agent.PostAsJsonAsync(CashFlows, deposit with { id = Guid.NewGuid(), currency = "usd" });
        Assert.Equal(HttpStatusCode.Conflict, repeatedDeposit.StatusCode);
        Assert.Equal(deposit.id, (await repeatedDeposit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("existing").GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(CashFlows, deposit with { id = Guid.NewGuid(), allowDuplicate = true })).StatusCode);
        await Factory.WithDbContextAsync(async db => Assert.Equal(2, await db.InvestmentCashFlows.IgnoreQueryFilters().CountAsync()));
    }

    private async Task<(HttpClient Owner, HttpClient Agent, HttpClient Reader, Guid AccountId, Guid InstrumentId)> ArrangeAsync()
    {
        var owner = await CreateSignedInClientAsync();
        var accountId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        await Factory.WithDbContextAsync(async db =>
        {
            db.InvestmentAccounts.Add(new InvestmentAccount { Id = accountId, Name = "Broker", BaseCurrency = "USD" });
            db.InvestmentInstruments.Add(new InvestmentInstrument { Id = instrumentId, Symbol = "EXAMPLE", Name = "Example", Currency = "USD", IsCustom = true });
            await db.SaveChangesAsync();
        });
        return (owner, await AgentAsync(owner, true), await AgentAsync(owner, false), accountId, instrumentId);
    }

    private async Task<HttpClient> AgentAsync(HttpClient owner, bool canAddInvestmentActivity)
    {
        using var response = await owner.PostAsJsonAsync("/api/personal-api-tokens",
            new { name = canAddInvestmentActivity ? "Writer" : "Reader", expiresInDays = 90, password = "Password123!", canAddInvestmentActivity });
        response.EnsureSuccessStatusCode();
        return CreateAuthenticatedClient((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!);
    }
}
