using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using FinancialAppApi.Filters;
using FinancialAppApi.Extensions;
using FinancialAppApi.Services;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/auth")]
[NoFinancialRefresh]
public class AuthController : ControllerBase
{
    private readonly AuthAccountService _authAccountService;
    private readonly AuthSessionService _authSessionService;
    private readonly AuthCookieService _authCookieService;

    public AuthController(
        AuthAccountService authAccountService,
        AuthSessionService authSessionService,
        AuthCookieService authCookieService)
    {
        _authAccountService = authAccountService;
        _authSessionService = authSessionService;
        _authCookieService = authCookieService;
    }

    private static string? GetClientIp(HttpContext context)
    {
        var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            return forwarded.Split(',')[0].Trim();
        }
        return context.Connection.RemoteIpAddress?.ToString();
    }

    private string? Username => HttpContext.Items["Username"] as string;

    // GET: api/auth/status
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(
        [FromQuery] string? username = null,
        [FromQuery] string? deviceCredentialId = null) =>
        await _authAccountService.GetStatusAsync(
            username,
            deviceCredentialId,
            HttpContext.RequestAborted);

    // POST: api/auth/register
    [HttpPost("register")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request) =>
        await _authAccountService.RegisterAsync(
            request.Username,
            request.Password,
            HttpContext.RequestAborted);

    private void SetAuthCookie(string token)
    {
        if (!Request.IsNativeClient()) _authCookieService.IssueSessionCookies(Response, token);
    }

    private void ClearAuthCookie() => _authCookieService.ClearSessionCookies(Response);

    // POST: api/auth/login
    [HttpPost("login")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        var result = await _authAccountService.LoginAsync(
            request.Username,
            request.Password,
            request.DeviceId,
            request.DeviceName,
            GetClientIp(HttpContext),
            HttpContext.Request.Headers["User-Agent"].ToString(),
            HttpContext.RequestAborted);

        if (result is OkObjectResult okResult && okResult.Value is not null)
        {
            var value = okResult.Value;
            var tokenProp = value.GetType().GetProperty("token")?.GetValue(value) as string;
            if (!string.IsNullOrEmpty(tokenProp))
            {
                SetAuthCookie(tokenProp);
            }
        }

        return result;
    }

    // POST: api/auth/login/2fa
    [HttpPost("login/2fa")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> LoginTwoFactor([FromBody] TwoFactorLoginRequest request)
    {
        var result = await _authAccountService.LoginTwoFactorAsync(
            request.PendingToken,
            request.Code,
            GetClientIp(HttpContext),
            HttpContext.Request.Headers["User-Agent"].ToString(),
            HttpContext.RequestAborted);

        if (result is OkObjectResult okResult && okResult.Value is not null)
        {
            var value = okResult.Value;
            var tokenProp = value.GetType().GetProperty("token")?.GetValue(value) as string;
            if (!string.IsNullOrEmpty(tokenProp))
            {
                SetAuthCookie(tokenProp);
            }
        }

        return result;
    }

    // GET: api/auth/csrf
    // A cross-origin SPA cannot read a cookie scoped to the API host. It obtains the
    // double-submit value from this CORS-protected response header after a page reload.
    [AuthorizeToken]
    [HttpGet("csrf")]
    public IActionResult RefreshCsrf()
    {
        if (Request.IsNativeClient()) return NoContent();
        _authCookieService.RefreshCsrfCookie(Response);
        return NoContent();
    }

    // POST: api/auth/logout
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        if (Request.TryGetBearerToken(out var token) == BearerTokenResult.Ok)
        {
            await _authSessionService.LogoutAsync(token, HttpContext.RequestAborted);
        }
        ClearAuthCookie();
        return Ok(new { message = "Logged out successfully" });
    }

    // POST: api/auth/lock
    [AuthorizeToken]
    [HttpPost("lock")]
    public async Task<IActionResult> LockSession()
    {
        if (Request.TryGetBearerToken(out var token) == BearerTokenResult.Ok &&
            await _authSessionService.LockSessionAsync(token, HttpContext.RequestAborted))
        {
            return Ok(new { message = "Session locked" });
        }
        return BadRequest(new { message = "Invalid session" });
    }

    public class VerifyPasswordRequest
    {
        public string Password { get; set; } = string.Empty;
    }

    // POST: api/auth/verify-password
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("verify-password")]
    public async Task<IActionResult> VerifyPassword([FromBody] VerifyPasswordRequest request)
    {
        Request.TryGetBearerToken(out var currentToken);
        return await _authAccountService.VerifyPasswordAsync(
            Username,
            request.Password,
            currentToken,
            HttpContext.RequestAborted);
    }

    // GET: api/auth/sessions
    [AuthorizeToken]
    [HttpGet("sessions")]
    public async Task<IActionResult> GetSessions()
    {
        if (string.IsNullOrEmpty(Username))
        {
            return Unauthorized();
        }

        Request.TryGetBearerToken(out var currentToken);
        var sessions = await _authSessionService.GetSessionsAsync(
            Username,
            currentToken,
            HttpContext.RequestAborted);
        return Ok(sessions);
    }

    // POST: api/auth/sessions/heartbeat
    [AuthorizeToken]
    [HttpPost("sessions/heartbeat")]
    public async Task<IActionResult> Heartbeat()
    {
        if (Request.TryGetBearerToken(out var token) == BearerTokenResult.Ok)
        {
            await _authSessionService.HeartbeatAsync(
                token,
                GetClientIp(HttpContext),
                HttpContext.Request.Headers["User-Agent"].ToString(),
                HttpContext.RequestAborted);
        }
        return NoContent();
    }

    // DELETE: api/auth/sessions/{id}
    [AuthorizeToken]
    [HttpDelete("sessions/{id:guid}")]
    public async Task<IActionResult> RevokeSession(Guid id)
    {
        if (string.IsNullOrEmpty(Username))
        {
            return Unauthorized();
        }

        await _authSessionService.RevokeSessionAsync(
            Username,
            id,
            HttpContext.RequestAborted);
        return NoContent();
    }

    // POST: api/auth/sessions/revoke-all
    [AuthorizeToken]
    [HttpPost("sessions/revoke-all")]
    public async Task<IActionResult> RevokeAllSessions([FromQuery] bool keepCurrent = true)
    {
        if (string.IsNullOrEmpty(Username))
        {
            return Unauthorized();
        }

        Request.TryGetBearerToken(out var currentToken);
        var revokedCount = await _authSessionService.RevokeAllSessionsAsync(
            Username,
            currentToken,
            keepCurrent,
            HttpContext.RequestAborted);
        return Ok(new { revokedCount });
    }

    // POST: api/auth/change-password
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        Request.TryGetBearerToken(out var currentToken);
        return await _authAccountService.ChangePasswordAsync(
            Username,
            request.CurrentPassword,
            request.NewPassword,
            currentToken,
            HttpContext.RequestAborted);
    }

    // GET: api/auth/2fa/status
    [AuthorizeToken]
    [HttpGet("2fa/status")]
    public async Task<IActionResult> GetTwoFactorStatus() =>
        await _authAccountService.GetTwoFactorStatusAsync(
            Username,
            HttpContext.RequestAborted);

    // POST: api/auth/2fa/totp/setup
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("2fa/totp/setup")]
    public async Task<IActionResult> SetupTotp([FromBody] VerifyPasswordRequest request)
    {
        Request.TryGetBearerToken(out var currentToken);
        return await _authAccountService.SetupTotpAsync(
            Username, request.Password, currentToken, HttpContext.RequestAborted);
    }

    // POST: api/auth/2fa/totp/enable
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("2fa/totp/enable")]
    public async Task<IActionResult> EnableTotp([FromBody] VerifyCodeRequest request)
    {
        Request.TryGetBearerToken(out var currentToken);
        return await _authAccountService.EnableTotpAsync(
            Username,
            request.Code,
            currentToken,
            HttpContext.RequestAborted);
    }

    // POST: api/auth/2fa/totp/disable
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("2fa/totp/disable")]
    public async Task<IActionResult> DisableTotp([FromBody] DisableTotpRequest request) =>
        await _authAccountService.DisableTotpAsync(
            Username,
            request.Password,
            request.Code,
            HttpContext.RequestAborted);

    // POST: api/auth/2fa/recovery-codes/regenerate
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("2fa/recovery-codes/regenerate")]
    public async Task<IActionResult> RegenerateRecoveryCodes([FromBody] RegenerateRecoveryCodesRequest request) =>
        await _authAccountService.RegenerateRecoveryCodesAsync(
            Username,
            request.Password,
            request.Code,
            HttpContext.RequestAborted);

    // GET: api/auth/security-questions/available
    [HttpGet("security-questions/available")]
    public IActionResult GetAvailableSecurityQuestions() =>
        Ok(AuthAccountService.GetAvailableSecurityQuestions());

    // POST: api/auth/security-questions/setup
    [AuthorizeToken]
    [HttpPost("security-questions/setup")]
    public async Task<IActionResult> SetupSecurityQuestions([FromBody] SetupSecurityQuestionsRequest request) =>
        await _authAccountService.SetupSecurityQuestionsAsync(
            Username,
            request.Answers,
            HttpContext.RequestAborted);

    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPut("security-questions")]
    public async Task<IActionResult> RotateSecurityQuestions([FromBody] RotateSecurityQuestionsRequest request) =>
        await _authAccountService.RotateSecurityQuestionsAsync(
            Username, request.Password, request.Code, request.Answers, HttpContext.RequestAborted);

    // POST: api/auth/security-questions/recovery/start
    [HttpPost("security-questions/recovery/start")]
    [EnableRateLimiting("authentication")]
    public IActionResult StartSecurityQuestionsRecovery([FromBody] SecurityQuestionsRecoveryStartRequest request) =>
        AuthAccountService.GetSecurityQuestionsForRecovery(request.Username);

    // POST: api/auth/security-questions/recovery/reset
    [HttpPost("security-questions/recovery/reset")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> ResetPasswordViaSecurityQuestions([FromBody] SecurityQuestionsRecoveryResetRequest request) =>
        await _authAccountService.VerifySecurityQuestionsAndResetPasswordAsync(
            request.Username,
            request.Answers,
            request.NewPassword,
            HttpContext.RequestAborted);
}

public class RegisterRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class LoginRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
}

public class TwoFactorLoginRequest
{
    public string PendingToken { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

public class ChangePasswordRequest
{
    public string CurrentPassword { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}

public class VerifyCodeRequest
{
    public string Code { get; set; } = string.Empty;
}

public class DisableTotpRequest
{
    public string Password { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

public class RegenerateRecoveryCodesRequest
{
    public string Password { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

public class SetupSecurityQuestionsRequest
{
    public List<QuestionAnswerDto> Answers { get; set; } = new();
}

public class RotateSecurityQuestionsRequest : SetupSecurityQuestionsRequest
{
    public string Password { get; set; } = string.Empty;
    public string? Code { get; set; }
}

public class SecurityQuestionsRecoveryStartRequest
{
    public string Username { get; set; } = string.Empty;
}

public class SecurityQuestionsRecoveryResetRequest
{
    public string Username { get; set; } = string.Empty;
    public List<QuestionAnswerDto> Answers { get; set; } = new();
    public string NewPassword { get; set; } = string.Empty;
}
