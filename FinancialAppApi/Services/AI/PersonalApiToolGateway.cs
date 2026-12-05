using System.Diagnostics;
using System.Text.Json.Nodes;
using FinancialAppApi.Services.AI.Agent;
using FinancialAppApi.Services.AI.Tools;

namespace FinancialAppApi.Services.AI;

public enum PersonalApiToolStatus
{
    Ok,
    NotFound,
    BadRequest,
    TooLarge,
    ServerError
}

// Body is the executor envelope on success and { "message": ... } otherwise.
public sealed record PersonalApiToolOutcome(PersonalApiToolStatus Status, JsonObject Body);

public sealed record PersonalApiToolDefinition(string Name, string Description, JsonObject Parameters);

// Runs allowlisted Ask AI tools for a personal API token: one call per request through the same
// executor the assistant uses, over a fresh, never-sensitive context. Evidence is discarded with
// the context. Tools only read; nothing here can write.
public sealed class PersonalApiToolGateway
{
    private readonly AiToolRegistry _registry;
    private readonly AiToolExecutor _executor;
    private readonly AiToolContextFactory _contexts;
    private readonly ILogger<PersonalApiToolGateway> _logger;
    private readonly IReadOnlySet<string> _allowed;

    public PersonalApiToolGateway(
        AiToolRegistry registry,
        AiToolExecutor executor,
        AiToolContextFactory contexts,
        ILogger<PersonalApiToolGateway> logger)
        : this(registry, executor, contexts, logger, PersonalApiToolAllowlist.Allowed)
    {
    }

    internal PersonalApiToolGateway(
        AiToolRegistry registry,
        AiToolExecutor executor,
        AiToolContextFactory contexts,
        ILogger<PersonalApiToolGateway> logger,
        IReadOnlySet<string> allowed)
    {
        _registry = registry;
        _executor = executor;
        _contexts = contexts;
        _logger = logger;
        _allowed = allowed;
    }

    // The registry is already ordered by name.
    public IReadOnlyList<PersonalApiToolDefinition> List() => _registry.Tools
        .Where(tool => _allowed.Contains(tool.Name))
        .Select(tool => new PersonalApiToolDefinition(tool.Name, tool.Description, tool.ParametersSchema))
        .ToList();

    public async Task<PersonalApiToolOutcome> RunAsync(
        string name,
        string? argumentsJson,
        Guid tokenId,
        CancellationToken cancellationToken)
    {
        if (!_allowed.Contains(name) || _registry.Find(name) is null)
        {
            return Failure(PersonalApiToolStatus.NotFound,
                "No such tool. GET /api/personal-api/tools lists the tools a token can run.");
        }

        var startedAt = Stopwatch.GetTimestamp();
        var context = await _contexts.CreateForPersonalTokenAsync(cancellationToken);
        var execution = await _executor.ExecuteAsync(
            new AiFunctionCall("personal-api", name, argumentsJson ?? "{}"), context, cancellationToken);
        var outcome = ToOutcome(execution);

        // Name, token and timing only: arguments and results can carry financial detail.
        _logger.LogInformation(
            "Personal API token {TokenId} ran tool {Tool} with status {Status} in {ElapsedMs:F0} ms.",
            tokenId, name, outcome.Status, Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        return outcome;
    }

    internal static PersonalApiToolOutcome ToOutcome(AiToolExecution execution)
    {
        var envelope = JsonNode.Parse(execution.Output)!.AsObject();
        if (execution.Succeeded)
        {
            // The sensitive-mode flag describes the in-app privacy setting, which a token ignores.
            envelope.Remove("sensitiveMode");
            return new PersonalApiToolOutcome(PersonalApiToolStatus.Ok, envelope);
        }

        var message = envelope["error"]?.GetValue<string>() ?? "The tool failed.";
        return execution.FailureKind switch
        {
            AiToolFailureKind.UnknownTool => Failure(PersonalApiToolStatus.NotFound, message),
            AiToolFailureKind.InvalidArguments => Failure(PersonalApiToolStatus.BadRequest, message),
            AiToolFailureKind.TooLarge => Failure(PersonalApiToolStatus.TooLarge, message),
            // Hidden and BudgetExhausted cannot happen with a never-sensitive, one-call context,
            // so they are server faults rather than something the caller can fix.
            _ => Failure(PersonalApiToolStatus.ServerError, "The tool failed on the server.")
        };
    }

    private static PersonalApiToolOutcome Failure(PersonalApiToolStatus status, string message) =>
        new(status, new JsonObject { ["message"] = message });
}
