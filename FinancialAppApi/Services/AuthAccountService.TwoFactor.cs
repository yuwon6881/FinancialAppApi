using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinancialAppApi.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class AuthAccountService
{
    public async Task<IActionResult> GetTwoFactorStatusAsync(
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username))
        {
            return new UnauthorizedResult();
        }

        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null)
        {
            return new UnauthorizedResult();
        }

        return new OkObjectResult(new { enabled = user.TotpEnabled });
    }

    public async Task<IActionResult> SetupTotpAsync(
        string? username,
        string? password,
        string? currentToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username))
        {
            return new UnauthorizedResult();
        }

        await using var lease = await LockAuthenticationAsync(username, cancellationToken);
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null)
        {
            return new UnauthorizedResult();
        }
        if (user.TotpEnabled)
        {
            return new BadRequestObjectResult(new { message = "Two-factor authentication is already enabled." });
        }

        var passwordFailure = await VerifyPasswordForSensitiveActionAsync(user, password, cancellationToken);
        if (passwordFailure is not null) return passwordFailure;

        if (string.IsNullOrEmpty(currentToken)) return new UnauthorizedResult();
        var secret = _totpService.GenerateSecret();
        var pending = new PendingTotpEnrollment(secret, EnrollmentSession(currentToken), DateTime.UtcNow.AddMinutes(10));
        user.PendingTotpSecret = _secretProtector.Protect(JsonSerializer.Serialize(pending));
        await _context.SaveChangesAsync(cancellationToken);

        return new OkObjectResult(new { secret, otpauthUri = _totpService.BuildOtpAuthUri(secret, username) });
    }

    public async Task<IActionResult> EnableTotpAsync(
        string? username,
        string? code,
        string? currentToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username))
        {
            return new UnauthorizedResult();
        }

        await using var lease = await LockAuthenticationAsync(username, cancellationToken);
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null || user.TotpEnabled || string.IsNullOrEmpty(user.PendingTotpSecret) || string.IsNullOrEmpty(currentToken))
        {
            return new BadRequestObjectResult(new { message = "Start two-factor setup first." });
        }

        var pending = ReadPendingEnrollment(user.PendingTotpSecret);
        if (pending is null || pending.ExpiresAt <= DateTime.UtcNow || pending.Session != EnrollmentSession(currentToken))
            return new BadRequestObjectResult(new { message = "Start two-factor setup again on this device." });

        if (!_totpService.ValidateCode(pending.Secret, code ?? string.Empty, out var timeStepMatched))
        {
            return new BadRequestObjectResult(new { message = "Invalid code." });
        }

        user.TotpSecret = _secretProtector.Protect(pending.Secret);
        user.PendingTotpSecret = null;
        user.TotpEnabled = true;
        user.LastTotpTimeStep = timeStepMatched;
        user.TwoFactorFailedAttempts = 0;
        user.TwoFactorLockedUntil = null;

        var recoveryCodes = await _recoveryCodeService.RegenerateAsync(
            username,
            user.Id,
            cancellationToken);
        await _authSessionService.RevokeOtherSessionsAsync(
            username,
            currentToken,
            cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        return new OkObjectResult(new { enabled = true, recoveryCodes });
    }

    public async Task<IActionResult> DisableTotpAsync(
        string? username,
        string? password,
        string? code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username))
        {
            return new UnauthorizedResult();
        }

        await using var lease = await LockAuthenticationAsync(username, cancellationToken);
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null || !user.TotpEnabled || string.IsNullOrEmpty(user.TotpSecret))
        {
            return new BadRequestObjectResult(new { message = "Two-factor authentication is not enabled." });
        }

        var passwordFailure = await VerifyPasswordForSensitiveActionAsync(user, password, cancellationToken);
        if (passwordFailure != null) return passwordFailure;

        if (!await VerifySecondFactorAsync(user, code, cancellationToken))
            return new BadRequestObjectResult(new { message = "Invalid code." });

        user.TotpEnabled = false;
        user.TotpSecret = null;
        user.PendingTotpSecret = null;
        user.LastTotpTimeStep = null;
        user.TwoFactorFailedAttempts = 0;
        user.TwoFactorLockedUntil = null;
        await _context.SaveChangesAsync(cancellationToken);
        await _recoveryCodeService.DeleteAllAsync(username, user.Id, cancellationToken);

        return new OkObjectResult(new { message = "Two-factor authentication disabled." });
    }

    public async Task<IActionResult> RegenerateRecoveryCodesAsync(
        string? username,
        string? password,
        string? code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username))
        {
            return new UnauthorizedResult();
        }

        await using var lease = await LockAuthenticationAsync(username, cancellationToken);
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null || !user.TotpEnabled || string.IsNullOrEmpty(user.TotpSecret))
        {
            return new BadRequestObjectResult(new { message = "Two-factor authentication is not enabled." });
        }

        var passwordFailure = await VerifyPasswordForSensitiveActionAsync(user, password, cancellationToken);
        if (passwordFailure != null) return passwordFailure;

        if (!await VerifySecondFactorAsync(user, code, cancellationToken))
            return new BadRequestObjectResult(new { message = "Invalid code." });

        var codes = await _recoveryCodeService.RegenerateAsync(
            username,
            user.Id,
            cancellationToken);
        return new OkObjectResult(new { recoveryCodes = codes });
    }

    private sealed record PendingTotpEnrollment(string Secret, string Session, DateTime ExpiresAt);

    private static string EnrollmentSession(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private PendingTotpEnrollment? ReadPendingEnrollment(string encrypted)
    {
        try
        {
            return JsonSerializer.Deserialize<PendingTotpEnrollment>(_secretProtector.Unprotect(encrypted));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private async Task<bool> VerifySecondFactorAsync(AppUser user, string? code, CancellationToken cancellationToken)
    {
        var secret = _secretProtector.Unprotect(user.TotpSecret!);
        if (_totpService.ValidateCode(secret, code ?? string.Empty, out var timeStep))
            return await TryClaimTotpTimeStepAsync(user, timeStep, cancellationToken);

        return await _recoveryCodeService.TryConsumeAsync(user.Username, code ?? string.Empty, user.Id, cancellationToken);
    }
}
