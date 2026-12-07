using System.Security.Cryptography;
using FinancialAppApi.Database;
using FinancialAppApi.Filters;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Controllers;

[ApiController]
[AuthorizeToken]
[NoFinancialRefresh]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/personal-api-tokens")]
public sealed class PersonalApiTokensController(AppDbContext db, AuthAccountService auth, PersonalApiAccessLimits limits) : ControllerBase
{
    public sealed record CreateToken(string? Name, int? ExpiresInDays, bool CanAddInvestmentActivity, string? Password);
    public sealed record TokenSummary(
        Guid Id, string Name, bool CanAddInvestmentActivity, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastUsedAt);

    [HttpGet]
    public async Task<IReadOnlyList<TokenSummary>> List(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await db.PersonalApiTokens.AsNoTracking().Where(x => x.ExpiresAt == null || x.ExpiresAt > now)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new TokenSummary(x.Id, x.Name, x.CanAddInvestmentActivity, x.CreatedAt, x.ExpiresAt, x.LastUsedAt))
            .ToListAsync(ct);
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateToken input, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (name is not { Length: > 0 and <= 80 })
            return BadRequest(new { message = "Enter a token name of up to 80 characters." });
        if (input.ExpiresInDays is not (null or 30 or 90 or 365))
            return BadRequest(new { message = "Choose a supported expiration." });
        var owner = db.RequireCurrentUserId();
        if (!limits.AllowCreation(HttpContext, owner))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many token creation requests." });
        var passwordFailure = await auth.VerifyCredentialManagementPasswordAsync(input.Password, ct);
        if (passwordFailure is not null) return passwordFailure;

        var secret = AllowPersonalApiTokenAttribute.Prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await using var tokenLock = await PostgresAdvisoryLock.AcquireAsync(db, "personal-api-tokens:" + owner, ct);
        var now = DateTime.UtcNow;
        var active = db.PersonalApiTokens.Where(x => x.ExpiresAt == null || x.ExpiresAt > now);
        var activeNames = await active.Select(x => x.Name).ToListAsync(ct);
        if (activeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            return Conflict(new { message = "An active token already uses this name." });
        if (activeNames.Count >= 20)
            return Conflict(new { message = "You can have up to 20 active personal API tokens. Revoke a token to create another." });

        var token = new PersonalApiToken
        {
            Id = Guid.NewGuid(),
            Name = name,
            Hash = AllowPersonalApiTokenAttribute.Hash(secret),
            CanAddInvestmentActivity = input.CanAddInvestmentActivity,
            CreatedAt = now,
            ExpiresAt = input.ExpiresInDays is int days ? now.AddDays(days) : null
        };
        db.PersonalApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created,
            new { token.Id, token.Name, token.CanAddInvestmentActivity, token.CreatedAt, token.ExpiresAt, token.LastUsedAt, Secret = secret });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        var token = await db.PersonalApiTokens.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (token is null) return NotFound();
        db.PersonalApiTokens.Remove(token);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
