using System.Text;
using FinancialAppApi.Filters;
using FinancialAppApi.Services.AI;
using Microsoft.AspNetCore.Mvc;

namespace FinancialAppApi.Controllers;

/// <summary>
/// Lets a personal API token run the allowlisted read-only Ask AI tools. Token only: a browser
/// session reaches these routes' authorization filter but is refused here, so the gateway adds no
/// session-reachable path. Running a tool writes nothing and so asks the client to refresh nothing.
/// </summary>
[ApiController]
[AuthorizeToken]
[NoFinancialRefresh]
[Route("api/personal-api/tools")]
public sealed class PersonalApiToolsController(PersonalApiToolGateway gateway) : ControllerBase
{
    internal const string VersionHeader = "X-Personal-Api-Tools-Version";
    // Tool arguments are a handful of short fields; anything larger is not a tool call.
    private const int MaxArgumentBytes = 64 * 1024;

    [HttpGet]
    [AllowPersonalApiToken]
    public IActionResult List()
    {
        if (NotAToken() is { } refused) return refused;
        Response.Headers[VersionHeader] = PersonalApiToolAllowlist.Version.ToString();
        return Ok(new
        {
            version = PersonalApiToolAllowlist.Version,
            tools = gateway.List().Select(tool => new
            {
                name = tool.Name,
                description = tool.Description,
                parameters = tool.Parameters
            })
        });
    }

    [HttpPost("{name}")]
    [AllowPersonalApiToken(PersonalApiAccess.RunTool)]
    public async Task<IActionResult> Run(string name, CancellationToken cancellationToken)
    {
        if (NotAToken() is { } refused) return refused;
        Response.Headers[VersionHeader] = PersonalApiToolAllowlist.Version.ToString();

        var arguments = await ReadArgumentsAsync(cancellationToken);
        if (arguments is null)
            return BadRequest(new { message = "Tool arguments are too large." });

        var tokenId = (Guid)HttpContext.Items[AllowPersonalApiTokenAttribute.TokenIdKey]!;
        var outcome = await gateway.RunAsync(name, arguments, tokenId, cancellationToken);
        var status = outcome.Status switch
        {
            PersonalApiToolStatus.Ok => StatusCodes.Status200OK,
            PersonalApiToolStatus.NotFound => StatusCodes.Status404NotFound,
            PersonalApiToolStatus.BadRequest => StatusCodes.Status400BadRequest,
            PersonalApiToolStatus.TooLarge => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status500InternalServerError
        };
        return new ContentResult
        {
            StatusCode = status,
            ContentType = "application/json; charset=utf-8",
            Content = outcome.Body.ToJsonString()
        };
    }

    // The route is token-only. The marker filter authenticates cookie sessions too, so the
    // credential kind is checked here, from the item only a token authentication sets.
    private ObjectResult? NotAToken() =>
        HttpContext.Items.ContainsKey(AllowPersonalApiTokenAttribute.TokenIdKey)
            ? null
            : new ObjectResult(new { message = "This operation requires a personal API token." })
                { StatusCode = StatusCodes.Status403Forbidden };

    // An empty body means "no arguments"; null means over the size limit.
    private async Task<string?> ReadArgumentsAsync(CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxArgumentBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        var text = Encoding.UTF8.GetString(buffer.ToArray());
        return string.IsNullOrWhiteSpace(text) ? "{}" : text;
    }
}
