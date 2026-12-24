using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinancialAppApi.Filters;
using FinancialAppApi.Services.AI;
using FinancialAppApi.Services.AI.Tools;
using FinancialAppApi.Tests.AiTools;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FinancialAppApi.Tests.Integration;

// What an external agent can rely on: which tools exist, their argument schemas, and that the
// published spec describes exactly the routes a token can use.
public sealed class PersonalApiToolContractTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    private const string GoldenName = "personal-api-tools.golden.json";

    [Fact]
    public void EveryRegisteredToolIsAllowedOrExcludedWithAReason()
    {
        using var scope = Factory.Services.CreateScope();
        var registered = scope.ServiceProvider.GetRequiredService<AiToolRegistry>().Tools.Select(tool => tool.Name).ToHashSet();

        Assert.Empty(PersonalApiToolAllowlist.Allowed.Intersect(PersonalApiToolAllowlist.Excluded.Keys));
        Assert.All(PersonalApiToolAllowlist.Excluded, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
        var undecided = registered.Except(PersonalApiToolAllowlist.Allowed).Except(PersonalApiToolAllowlist.Excluded.Keys).ToList();
        Assert.True(undecided.Count == 0,
            "Decide whether a personal API token may run: " + string.Join(", ", undecided) +
            " (add to PersonalApiToolAllowlist.Allowed or Excluded with a reason).");
        var stale = PersonalApiToolAllowlist.Allowed.Concat(PersonalApiToolAllowlist.Excluded.Keys).Except(registered).ToList();
        Assert.True(stale.Count == 0, "Allowlist names no registered tool: " + string.Join(", ", stale));
    }

    // Prompt tuning may reword descriptions (tool and property level) freely; names and parameter schemas are the contract.
    // To change one deliberately, regenerate with UPDATE_PERSONAL_API_GOLDEN=1 and reconsider the
    // version in PersonalApiToolAllowlist.
    [Fact]
    public async Task ExposedToolNamesAndParameterSchemasMatchTheGoldenFile()
    {
        var token = await SeedUserAndSessionAsync();
        using var owner = CreateAuthenticatedClient(token);
        var created = await owner.PostAsJsonAsync("/api/personal-api-tokens",
            new { name = "Muse read", expiresInDays = 90, password = "Password123!" });
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        using var agent = CreateAuthenticatedClient(secret);

        var listing = JsonNode.Parse(await agent.GetStringAsync("/api/personal-api/tools"))!.AsObject();
        var actual = new JsonObject
        {
            ["version"] = listing["version"]!.DeepClone(),
            ["tools"] = new JsonArray(listing["tools"]!.AsArray().Select(tool => (JsonNode)new JsonObject
            {
                ["name"] = tool!["name"]!.DeepClone(),
                ["parameters"] = WithoutDescriptions(tool["parameters"]!.DeepClone())
            }).ToArray())
        };
        var path = GoldenPath();
        if (Environment.GetEnvironmentVariable("UPDATE_PERSONAL_API_GOLDEN") == "1")
        {
            File.WriteAllText(path, actual.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }

        var golden = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.True(JsonNode.DeepEquals(golden, actual),
            "The exposed tool contract changed. If deliberate, regenerate " + GoldenName + " and consider the gateway version.");
    }

    [Fact]
    public void SpecListsExactlyTheRoutesMarkedForTokens_IncludingTheGateway()
    {
        var spec = JsonNode.Parse(File.ReadAllText(Path.Combine(ProductionRoot(), "PersonalApi.openapi.json")))!;
        var documented = spec["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(operation => $"{operation.Key.ToUpperInvariant()} {path.Key}"))
            .Order(StringComparer.Ordinal).ToList();

        var marked = Factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .Where(action => action.EndpointMetadata.OfType<AllowPersonalApiTokenAttribute>().Any())
            .SelectMany(action => action.ActionConstraints!.OfType<HttpMethodActionConstraint>()
                .SelectMany(constraint => constraint.HttpMethods)
                .Select(method => $"{method.ToUpperInvariant()} /{StripConstraints(action.AttributeRouteInfo!.Template!)}"))
            .Order(StringComparer.Ordinal).ToList();

        Assert.Equal(marked, documented);
        Assert.Contains("GET /api/personal-api/tools", documented);
        Assert.Contains("POST /api/personal-api/tools/{name}", documented);
    }

    [Fact]
    public async Task ExecutorReportsATypedFailureKindForEveryFailurePath()
    {
        var executor = AiToolTestSupport.NewExecutor(
            new FailingTool("bad_args", new AiToolArgumentException("nope")),
            new FailingTool("broken", new InvalidOperationException("boom")),
            new FailingTool("huge", null, hugeResult: true),
            new FailingTool("secret", null, AiToolSensitivity.HiddenWhenSensitive));

        async Task<AiToolFailureKind> Kind(string tool, AiToolContext context) =>
            (await AiToolTestSupport.RunAsync(executor, context, tool)).FailureKind;

        var big = new AiTurnBudget(1, 100_000, 100_000);
        Assert.Equal(AiToolFailureKind.UnknownTool, await Kind("missing", AiToolTestSupport.NewContext()));
        Assert.Equal(AiToolFailureKind.InvalidArguments, await Kind("bad_args", AiToolTestSupport.NewContext()));
        Assert.Equal(AiToolFailureKind.ServerError, await Kind("broken", AiToolTestSupport.NewContext()));
        Assert.Equal(AiToolFailureKind.TooLarge, await Kind("huge", AiToolTestSupport.NewContext(budget: big)));
        Assert.Equal(AiToolFailureKind.Hidden, await Kind("secret", AiToolTestSupport.NewContext(sensitive: true)));
        var exhausted = AiToolTestSupport.NewContext(budget: new AiTurnBudget(0));
        Assert.Equal(AiToolFailureKind.BudgetExhausted, await Kind("broken", exhausted));
    }

    [Fact]
    public async Task GatewayMapsFailureKindsToStatuses_AndDropsSensitiveMode()
    {
        var executor = AiToolTestSupport.NewExecutor(
            new FailingTool("bad_args", new AiToolArgumentException("nope")),
            new FailingTool("broken", new InvalidOperationException("boom")),
            new FailingTool("huge", null, hugeResult: true),
            new FailingTool("fine", null));
        async Task<PersonalApiToolOutcome> Run(string tool) =>
            PersonalApiToolGateway.ToOutcome(await AiToolTestSupport.RunAsync(
                executor, AiToolTestSupport.NewContext(budget: new AiTurnBudget(1, 100_000, 100_000)), tool));

        Assert.Equal(PersonalApiToolStatus.NotFound, (await Run("missing")).Status);
        Assert.Equal(PersonalApiToolStatus.BadRequest, (await Run("bad_args")).Status);
        Assert.Equal(PersonalApiToolStatus.TooLarge, (await Run("huge")).Status);
        var server = await Run("broken");
        Assert.Equal(PersonalApiToolStatus.ServerError, server.Status);
        Assert.DoesNotContain("boom", server.Body.ToJsonString());
        var ok = await Run("fine");
        Assert.Equal(PersonalApiToolStatus.Ok, ok.Status);
        Assert.False(ok.Body.ContainsKey("sensitiveMode"));
        Assert.True(ok.Body["ok"]!.GetValue<bool>());
    }

    // Property descriptions are prompt text too. A string-valued "description" is documentation; a
    // property that is itself named description is an object under "properties" and stays.
    private static JsonNode WithoutDescriptions(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (key == "description" && obj[key] is JsonValue) obj.Remove(key);
                    else if (obj[key] is { } child) WithoutDescriptions(child);
                }
                break;
            case JsonArray array:
                foreach (var item in array) if (item is not null) WithoutDescriptions(item);
                break;
        }
        return node;
    }

    private static string StripConstraints(string template) =>
        System.Text.RegularExpressions.Regex.Replace(template, @"\{(\w+)(:[^}]*)?\}", "{$1}");

    private static string ProductionRoot() => Path.Combine(RepositoryRoot(), "FinancialAppApi");

    private static string GoldenPath() => Path.Combine(RepositoryRoot(), "FinancialAppApi.Tests", "Integration", GoldenName);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FinancialAppApi", "FinancialAppApi.csproj")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    private sealed class FailingTool(
        string name, Exception? throws, AiToolSensitivity sensitivity = AiToolSensitivity.None, bool hugeResult = false) : IAiTool
    {
        public string Name => name;
        public string Description => "test";
        public JsonObject ParametersSchema { get; } = AiToolSchema.Object([]);
        public AiToolSensitivity Sensitivity => sensitivity;
        public string ProgressLabel(AiToolArgs args) => "Testing";

        public Task<AiToolResult> ExecuteAsync(AiToolArgs args, AiToolContext context, CancellationToken cancellationToken) =>
            throws is not null
                ? throw throws
                : Task.FromResult(AiToolResult.Of(new { text = hugeResult ? new string('x', 150_000) : "ok" }));
    }
}
