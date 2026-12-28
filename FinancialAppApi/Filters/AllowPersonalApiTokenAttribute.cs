using System.Security.Cryptography;
using System.Text;
using FinancialAppApi.Database;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Filters;

public enum PersonalApiAccess
{
    Read,
    SimulateForecast,
    // POST /api/personal-api/tools/{name}: run one allowlisted read-only Ask AI tool.
    RunTool,
    // Add, correct, or delete investment activity, or add an investment for it to belong to; requires the
    // token's CanAddInvestmentActivity grant.
    WriteInvestmentActivity,
    // Look an investment up before adding it. A read, but each lookup can spend shared market-data
    // quota, so only a token that can act on the answer may ask.
    FindInvestment
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowPersonalApiTokenAttribute(PersonalApiAccess access = PersonalApiAccess.Read) : Attribute
{
    public PersonalApiAccess Access { get; } = access;
    internal const string Prefix = "fin_pat_";
    internal const string TokenIdKey = "PersonalApiTokenId";

    internal static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    internal static async Task AuthenticateAsync(
        string secret, ActionExecutingContext context, ActionExecutionDelegate next, AppDbContext db)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var limits = http.RequestServices.GetRequiredService<PersonalApiAccessLimits>();
        if (!limits.AllowAddress(http))
        {
            context.Result = new StatusCodeResult(StatusCodes.Status429TooManyRequests);
            return;
        }
        var grant = context.ActionDescriptor.EndpointMetadata.OfType<AllowPersonalApiTokenAttribute>().SingleOrDefault();
        if (!http.Request.Headers.ContainsKey("Authorization") || secret.Length != Prefix.Length + 64)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        var ct = http.RequestAborted;
        var now = DateTime.UtcNow;
        // Resolve the owner from the credential before binding the tenant filter.
        var token = await db.PersonalApiTokens.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(
            x => x.Hash == Hash(secret) && (x.ExpiresAt == null || x.ExpiresAt > now), ct);
        if (token is null)
        {
            context.Result = new UnauthorizedObjectResult(new { message = "Invalid or expired personal API token." });
            return;
        }
        var allowed = grant?.Access switch
        {
            PersonalApiAccess.Read => HttpMethods.IsGet(http.Request.Method),
            PersonalApiAccess.SimulateForecast or PersonalApiAccess.RunTool => HttpMethods.IsPost(http.Request.Method),
            PersonalApiAccess.WriteInvestmentActivity => token.CanAddInvestmentActivity &&
                (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) ||
                 HttpMethods.IsDelete(http.Request.Method)),
            PersonalApiAccess.FindInvestment => token.CanAddInvestmentActivity && HttpMethods.IsGet(http.Request.Method),
            _ => false
        };
        if (!allowed)
        {
            context.Result = new ObjectResult(new { message = "This personal API token cannot access this operation." })
                { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }

        if (!limits.AllowToken(http, token.Id))
        {
            context.Result = new StatusCodeResult(StatusCodes.Status429TooManyRequests);
            return;
        }

        db.SetCurrentUser(token.UserId);
        http.Items["UserId"] = token.UserId;
        http.Items[TokenIdKey] = token.Id;
        var cutoff = now.AddHours(-1);
        if (db.Database.IsRelational() && (token.LastUsedAt is null || token.LastUsedAt < cutoff))
        {
            await db.PersonalApiTokens.Where(x => x.Id == token.Id && (x.LastUsedAt == null || x.LastUsedAt < cutoff))
                .ExecuteUpdateAsync(updates => updates.SetProperty(x => x.LastUsedAt, now), ct);
        }

        // Tools call services that obfuscate amounts for the browser wire format, so a tool run needs plain amounts too.
        using var amountFormat = grant?.Access is PersonalApiAccess.Read or PersonalApiAccess.RunTool ? ObfuscationHelper.ReadableAmounts() : null;
        var result = await next();
        if (grant?.Access != PersonalApiAccess.WriteInvestmentActivity) return;
        var logger = http.RequestServices.GetRequiredService<ILogger<AllowPersonalApiTokenAttribute>>();
        if (result.Result is ObjectResult { StatusCode: StatusCodes.Status201Created } created)
        {
            logger.LogInformation("Personal API token {TokenId} added investment activity at {ActivityLocation}.",
                token.Id, (created as CreatedResult)?.Location);
        }
        else if (!HttpMethods.IsPost(http.Request.Method) &&
                 result.Result is NoContentResult or ObjectResult { StatusCode: StatusCodes.Status200OK })
        {
            logger.LogInformation("Personal API token {TokenId} {Change} investment activity at {ActivityPath}.",
                token.Id, HttpMethods.IsDelete(http.Request.Method) ? "deleted" : "corrected", http.Request.Path.Value);
        }
    }
}
