using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.AI;
using FinancialAppApi.Services.AI.Agent;
using FinancialAppApi.Services.AI.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinancialAppApi.Tests.Integration;

public sealed class PersonalApiToolGatewayTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    private const string ToolsPath = "/api/personal-api/tools";

    [Fact]
    public async Task List_ReturnsExactlyTheAllowlist_SortedAndUncached()
    {
        using var agent = await CreateTokenClientAsync();

        using var response = await agent.GetAsync(ToolsPath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("X-Personal-Api-Tools-Version").Single());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        var names = body.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToList();
        Assert.Equal(PersonalApiToolAllowlist.Allowed.Order(StringComparer.Ordinal).ToList(), names);
        Assert.All(body.GetProperty("tools").EnumerateArray(), tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()));
            Assert.Equal(JsonValueKind.Object, tool.GetProperty("parameters").ValueKind);
        });
    }

    [Fact]
    public async Task Run_GetAccounts_ReturnsTheDirectToolDataInTheExecutorEnvelopeWithoutSensitiveMode()
    {
        using var owner = await CreateSignedInClientAsync();
        using var agent = await CreateTokenClientAsync(owner);

        using var response = await agent.PostAsync($"{ToolsPath}/get_accounts", null);

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("1", response.Headers.GetValues("X-Personal-Api-Tools-Version").Single());
        var envelope = JsonNode.Parse(text)!.AsObject();
        Assert.True(envelope["ok"]!.GetValue<bool>());
        Assert.False(envelope.ContainsKey("sensitiveMode"));
        Assert.Equal(4, envelope["data"]!["accounts"]!.AsArray().Count);

        // The same tool, called directly with the gateway's context, gives the same data.
        JsonNode? direct = null;
        await Factory.WithDbContextAsync(async db =>
        {
            using var scope = Factory.Services.CreateScope();
            var scoped = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            scoped.SetCurrentUser(db.CurrentUserId!);
            var context = await scope.ServiceProvider.GetRequiredService<AiToolContextFactory>()
                .CreateForPersonalTokenAsync(CancellationToken.None);
            var run = await scope.ServiceProvider.GetRequiredService<AiToolExecutor>().ExecuteAsync(
                new AiFunctionCall("direct", "get_accounts", "{}"), context, CancellationToken.None);
            direct = JsonNode.Parse(run.Output)!["data"];
        });
        Assert.True(JsonNode.DeepEquals(direct, envelope["data"]), text);
    }

    // The key regression: a user whose privacy setting hides sensitive data must not hide it from a
    // token. The executor re-reads the setting around every call, so the context's refresh delegate
    // matters as much as its initial flag.
    [Fact]
    public async Task HideSensitiveSetting_DoesNotHideOrMaskAnythingFromAToken()
    {
        using var owner = await CreateSignedInClientAsync();
        await Factory.WithDbContextAsync(async db =>
        {
            // Signing in may already have seeded a default row; the user has exactly one, hiding data.
            db.FinancialSettings.RemoveRange(await db.FinancialSettings.ToListAsync());
            db.FinancialSettings.Add(new FinancialSetting { HideSensitive = true, CycleDay = 25, Currency = "MYR" });
            await db.SaveChangesAsync();
        });
        using var agent = await CreateTokenClientAsync(owner);

        foreach (var hiddenWhenSensitive in new[] { "get_investments", "forecast_cash_flow" })
        {
            using var response = await agent.PostAsync($"{ToolsPath}/{hiddenWhenSensitive}", null);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{hiddenWhenSensitive}: {text}");
            Assert.DoesNotContain("Hidden by sensitive mode", text);
            Assert.True(JsonNode.Parse(text)!["ok"]!.GetValue<bool>(), text);
        }

        using var accounts = await agent.PostAsync($"{ToolsPath}/get_accounts", null);
        var accountList = (await accounts.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("accounts");
        Assert.All(accountList.EnumerateArray(), account => Assert.True(account.TryGetProperty("balance", out _)));

        // The in-app assistant still honours the setting for the same user.
        await Factory.WithDbContextAsync(async db =>
        {
            using var scope = Factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<AppDbContext>().SetCurrentUser(db.CurrentUserId!);
            var context = await scope.ServiceProvider.GetRequiredService<AiToolContextFactory>()
                .CreateAsync(forceSensitiveMode: false, CancellationToken.None);
            Assert.True(context.SensitiveMode);
        });
    }

    [Fact]
    public async Task UserWithNoSettingsRow_GetsDataAndNoSettingsRowIsCreated()
    {
        using var owner = await CreateSignedInClientAsync();
        using var agent = await CreateTokenClientAsync(owner);
        // Signing in and creating the token may seed settings; start the gateway from none.
        await Factory.WithDbContextAsync(async db =>
        {
            db.FinancialSettings.RemoveRange(await db.FinancialSettings.ToListAsync());
            await db.SaveChangesAsync();
            Assert.Equal(0, await db.FinancialSettings.CountAsync());
        });

        foreach (var tool in PersonalApiToolAllowlist.Allowed.Order(StringComparer.Ordinal))
        {
            using var response = await agent.PostAsync($"{ToolsPath}/{tool}", null);
            // A tool may reject empty arguments (a 400), but never fail on the server or hide itself.
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest,
                $"{tool}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        using var accounts = await agent.PostAsync($"{ToolsPath}/get_accounts", null);
        Assert.Equal(HttpStatusCode.OK, accounts.StatusCode);
        await Factory.WithDbContextAsync(async db =>
            Assert.Equal(0, await db.FinancialSettings.IgnoreQueryFilters().CountAsync()));
    }

    [Fact]
    public async Task BrowserSessions_AreRefusedOnBothRoutes()
    {
        var session = await SeedUserAndSessionAsync();
        using var bearerSession = CreateAuthenticatedClient(session);
        Assert.Equal(HttpStatusCode.Forbidden, (await bearerSession.GetAsync(ToolsPath)).StatusCode);
        using var runAsSession = await bearerSession.PostAsync($"{ToolsPath}/get_accounts", null);
        Assert.Equal(HttpStatusCode.Forbidden, runAsSession.StatusCode);
        Assert.False(string.IsNullOrEmpty((await runAsSession.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()));

        // A cookie session with a valid CSRF pair is a browser session too.
        using var cookie = CreateClient();
        cookie.DefaultRequestHeaders.Add("Cookie", $"auth_token={session}; csrf_token=csrf-value");
        cookie.DefaultRequestHeaders.Add("X-CSRF-Token", "csrf-value");
        Assert.Equal(HttpStatusCode.Forbidden, (await cookie.GetAsync(ToolsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cookie.PostAsync($"{ToolsPath}/get_accounts", null)).StatusCode);
    }

    [Fact]
    public async Task AnExplicitPersonalBearerCanRunAToolWithASessionCookieAndNoCsrfHeader()
    {
        var session = await SeedUserAndSessionAsync();
        using var owner = CreateAuthenticatedClient(session);
        using var agent = await CreateTokenClientAsync(owner);
        agent.DefaultRequestHeaders.Add("Cookie", $"auth_token={session}");

        using var run = await agent.PostAsync($"{ToolsPath}/get_accounts", null);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);

        using var unknown = CreateAuthenticatedClient("fin_pat_" + new string('b', 64));
        unknown.DefaultRequestHeaders.Add("Cookie", $"auth_token={session}");
        using var refused = await unknown.PostAsync($"{ToolsPath}/get_accounts", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task MissingOrUnknownCredentials_AreUnauthorized()
    {
        using var anonymous = CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(ToolsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync($"{ToolsPath}/get_accounts", null)).StatusCode);
        using var unknown = CreateAuthenticatedClient("fin_pat_" + new string('b', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, (await unknown.PostAsync($"{ToolsPath}/get_accounts", null)).StatusCode);
    }

    [Fact]
    public async Task UnknownTool_Is404_AndBadArguments_Are400WithAMessage()
    {
        using var agent = await CreateTokenClientAsync();

        using var unknown = await agent.PostAsync($"{ToolsPath}/not_a_tool", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.False(string.IsNullOrEmpty((await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()));

        foreach (var arguments in new[] { "{\"range\":\"bogus\"}", "[1,2]", "{not json" })
        {
            using var content = new StringContent(arguments, Encoding.UTF8, "application/json");
            using var response = await agent.PostAsync($"{ToolsPath}/get_investments", content);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{arguments}: {response.StatusCode} {text}");
            Assert.False(string.IsNullOrEmpty(JsonNode.Parse(text)!["message"]!.GetValue<string>()));
        }

        using var oversized = new StringContent("{\"x\":\"" + new string('a', 70_000) + "\"}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsync($"{ToolsPath}/get_investments", oversized)).StatusCode);
    }

    [Fact]
    public async Task ATokenOnlySeesItsOwnersRecords()
    {
        using var _ = await CreateSignedInClientAsync();
        using var bobOwner = CreateAuthenticatedClient(await SeedUserAndSessionAsync("bob", seedCategories: false, seedAccounts: false));
        using var bob = await CreateTokenClientAsync(bobOwner);

        using var response = await bob.PostAsync($"{ToolsPath}/get_accounts", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.Equal(0, data.GetProperty("accounts").GetArrayLength());
    }

    [Fact]
    public async Task ATokenCannotReachAskAiRoutes_OrAnyUnmarkedWrite()
    {
        using var owner = await CreateSignedInClientAsync();
        using var agent = await CreateTokenClientAsync(owner);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync("/api/ai/chat", JsonContent.Create(new { message = "hello" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync("/api/ai/chat/stream", JsonContent.Create(new { message = "hello" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/ai/conversation")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.DeleteAsync("/api/ai/conversation")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync($"/api/ai/action-batches/{Guid.NewGuid()}/resolve",
            JsonContent.Create(new { resolution = "accept" }))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync($"/api/loans/repayments/{Guid.NewGuid()}/undo", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PutAsync($"/api/recurring-payments/{Guid.NewGuid()}/toggle", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.DeleteAsync($"/api/transactions/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync("/api/personal-api-tokens", JsonContent.Create(new { name = "x", expiresInDays = 90, password = "Password123!" }))).StatusCode);
    }

    private async Task<HttpClient> CreateTokenClientAsync(HttpClient? owner = null)
    {
        owner ??= await CreateSignedInClientAsync();
        var response = await owner.PostAsJsonAsync("/api/personal-api-tokens",
            new { name = "Muse read", expiresInDays = 90, password = "Password123!", canAddInvestmentActivity = false });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var secret = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }
}
