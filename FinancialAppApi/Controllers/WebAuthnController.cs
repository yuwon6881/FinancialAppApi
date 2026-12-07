using Fido2NetLib;
using Microsoft.AspNetCore.Mvc;
using FinancialAppApi.Filters;
using FinancialAppApi.Extensions;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.RateLimiting;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/auth/webauthn")]
[NoFinancialRefresh]
public class WebAuthnController : ControllerBase
{
    private readonly WebAuthnService _webAuthnService;
    private readonly AuthCookieService _authCookieService;

    public WebAuthnController(WebAuthnService webAuthnService, AuthCookieService authCookieService)
    {
        _webAuthnService = webAuthnService;
        _authCookieService = authCookieService;
    }

    private string? Username => HttpContext.Items["Username"] as string;
    private string? RequestOrigin => Request.Headers.Origin.ToString();
    private string FallbackOrigin => $"{Request.Scheme}://{Request.Host}";

    // POST api/auth/webauthn/register/options
    [AuthorizeToken]
    [EnableRateLimiting("password-verification")]
    [HttpPost("register/options")]
    public async Task<IActionResult> RegisterOptions(
        [FromBody] AuthController.VerifyPasswordRequest request,
        [FromServices] AuthAccountService accountService)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var failure = await accountService.VerifyCredentialManagementPasswordAsync(request.Password, cancellationToken);
        if (failure is not null) return failure;

        return await _webAuthnService.RegisterOptionsAsync(Username, RequestOrigin, FallbackOrigin, cancellationToken);
    }

    public class RegisterVerifyRequest
    {
        public string ChallengeId { get; set; } = string.Empty;
        public AuthenticatorAttestationRawResponse Credential { get; set; } = null!;
        public string? DeviceLabel { get; set; }
    }

    // POST api/auth/webauthn/register/verify
    [AuthorizeToken]
    [HttpPost("register/verify")]
    public async Task<IActionResult> RegisterVerify([FromBody] RegisterVerifyRequest request) =>
        await _webAuthnService.RegisterVerifyAsync(
            Username,
            request.ChallengeId,
            request.Credential,
            request.DeviceLabel,
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);

    // POST api/auth/webauthn/login/options
    [HttpPost("login/options")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> LoginOptions([FromQuery] string? username = null) =>
        await _webAuthnService.LoginOptionsAsync(
            RequestOrigin,
            FallbackOrigin,
            username,
            HttpContext.RequestAborted);

    public class LoginVerifyRequest
    {
        public string ChallengeId { get; set; } = string.Empty;
        public AuthenticatorAssertionRawResponse Credential { get; set; } = null!;
        public string? DeviceId { get; set; }
        public string? DeviceName { get; set; }
    }

    // POST api/auth/webauthn/login/verify
    [HttpPost("login/verify")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> LoginVerify([FromBody] LoginVerifyRequest request)
    {
        var result = await _webAuthnService.LoginVerifyAsync(
            request.ChallengeId,
            request.Credential,
            request.DeviceId,
            request.DeviceName,
            GetClientIp(),
            Request.Headers["User-Agent"].ToString(),
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);

        if (result is OkObjectResult okResult && okResult.Value is not null)
        {
            var value = okResult.Value;
            var tokenProp = value.GetType().GetProperty("token")?.GetValue(value) as string;
            if (!string.IsNullOrEmpty(tokenProp))
            {
                if (!Request.IsNativeClient()) _authCookieService.IssueSessionCookies(Response, tokenProp);
            }
        }

        return result;
    }

    // POST api/auth/webauthn/assert/options
    [AuthorizeToken]
    [HttpPost("assert/options")]
    public async Task<IActionResult> AssertOptions() =>
        await _webAuthnService.AssertOptionsAsync(
            Username,
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);

    public class AssertVerifyRequest
    {
        public string ChallengeId { get; set; } = string.Empty;
        public AuthenticatorAssertionRawResponse Credential { get; set; } = null!;
    }

    // POST api/auth/webauthn/assert/verify
    [AuthorizeToken]
    [HttpPost("assert/verify")]
    public async Task<IActionResult> AssertVerify([FromBody] AssertVerifyRequest request)
    {
        Request.TryGetBearerToken(out var token);
        return await _webAuthnService.AssertVerifyAsync(
            Username,
            request.ChallengeId,
            request.Credential,
            token,
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);
    }

    // POST api/auth/webauthn/restore/options
    [AuthorizeToken]
    [HttpPost("restore/options")]
    public async Task<IActionResult> RestoreOptions() =>
        await _webAuthnService.RestoreOptionsAsync(
            Username,
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);

    public class RestoreVerifyRequest
    {
        public string ChallengeId { get; set; } = string.Empty;
        public AuthenticatorAssertionRawResponse Credential { get; set; } = null!;
        // "platform" or "cross-platform", as PublicKeyCredential.authenticatorAttachment reports it.
        public string? AuthenticatorAttachment { get; set; }
    }

    // POST api/auth/webauthn/restore/verify
    [AuthorizeToken]
    [HttpPost("restore/verify")]
    public async Task<IActionResult> RestoreVerify([FromBody] RestoreVerifyRequest request) =>
        await _webAuthnService.RestoreVerifyAsync(
            Username,
            request.ChallengeId,
            request.Credential,
            request.AuthenticatorAttachment,
            RequestOrigin,
            FallbackOrigin,
            HttpContext.RequestAborted);

    // GET api/auth/webauthn/credentials
    [AuthorizeToken]
    [HttpGet("credentials")]
    public async Task<IActionResult> ListCredentials() =>
        await _webAuthnService.ListCredentialsAsync(
            Username,
            HttpContext.RequestAborted);

    // DELETE api/auth/webauthn/credentials/{id}
    [AuthorizeToken]
    [HttpDelete("credentials/{id}")]
    public async Task<IActionResult> DeleteCredential(string id) =>
        await _webAuthnService.DeleteCredentialAsync(
            Username,
            id,
            HttpContext.RequestAborted);

    private string? GetClientIp()
    {
        var forwarded = Request.Headers["X-Forwarded-For"].ToString();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            return forwarded.Split(',')[0].Trim();
        }
        return HttpContext.Connection.RemoteIpAddress?.ToString();
    }
}
