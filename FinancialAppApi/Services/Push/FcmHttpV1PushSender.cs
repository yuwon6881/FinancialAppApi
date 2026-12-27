using System.Net.Http.Headers;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Push;

// Sends via the FCM HTTP v1 REST API using Application Default Credentials for the OAuth2
// access token, rather than a legacy server key. This is the credential path Cloud Run already
// gets for free from its attached service account, so no secret ever needs to be stored.
public sealed class FcmHttpV1PushSender : IFcmPushSender
{
    private const string MessagingScope = "https://www.googleapis.com/auth/firebase.messaging";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<FcmHttpV1PushSender> _logger;
    private GoogleCredential? _scopedCredential;

    public FcmHttpV1PushSender(HttpClient httpClient, IConfiguration configuration, ILogger<FcmHttpV1PushSender> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<FcmSendResult> SendAsync(string fcmToken, PushNotificationContent content, CancellationToken cancellationToken = default)
    {
        var projectId = _configuration["Fcm:ProjectId"];
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new FcmSendResult(FcmSendStatus.TransientFailure, "Fcm:ProjectId is not configured.");
        }

        string accessToken;
        try
        {
            accessToken = await GetAccessTokenAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not obtain Application Default Credentials for FCM.");
            return new FcmSendResult(FcmSendStatus.TransientFailure, "ADC token acquisition failed.");
        }

        var message = BuildMessage(fcmToken, content, DateTimeOffset.UtcNow);
        var payload = new { message };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://fcm.googleapis.com/v1/projects/{projectId}/messages:send")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            // Never log the token or the notification content here — only the outcome. A
            // network-level failure (timeout, DNS, connection reset) must fail this single
            // device closed rather than throw and take the whole dispatch run down with it.
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return new FcmSendResult(FcmSendStatus.Sent);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (IsInvalidOrUnregistered(body))
            {
                return new FcmSendResult(FcmSendStatus.InvalidOrUnregistered);
            }

            _logger.LogWarning("FCM send failed with status {StatusCode}.", response.StatusCode);
            return new FcmSendResult(FcmSendStatus.TransientFailure, $"FCM responded {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "FCM send failed before a delivery result could be read.");
            return new FcmSendResult(FcmSendStatus.TransientFailure, "FCM delivery could not be confirmed.");
        }
    }

    internal static Dictionary<string, object?> BuildMessage(
        string fcmToken,
        PushNotificationContent content,
        DateTimeOffset now)
    {
        var data = new Dictionary<string, string>(content.Data)
        {
            ["kind"] = content.Kind,
            ["title"] = content.Title,
            ["body"] = content.Body,
            ["tag"] = content.Tag,
            ["route"] = content.Route
        };
        var ttlSeconds = Math.Max(1, (long)content.TimeToLive.TotalSeconds);

        return PushPlatform.Normalize(content.Platform) switch
        {
            PushPlatform.Android => new Dictionary<string, object?>
            {
                ["token"] = fcmToken,
                ["data"] = data,
                ["android"] = new
                {
                    priority = "HIGH",
                    ttl = $"{ttlSeconds}s",
                    notification = new
                    {
                        title = content.Title,
                        body = content.Body,
                        channelId = AndroidChannel(content),
                        tag = content.Tag,
                        // Full notification previews are the product default. PUBLIC tells Android
                        // to show the supplied title and body on the lock screen when OS settings
                        // permit notification content there.
                        visibility = "PUBLIC"
                    }
                },
            },
            PushPlatform.Ios => new Dictionary<string, object?>
            {
                ["token"] = fcmToken,
                ["data"] = data,
                ["apns"] = new
                {
                    headers = new Dictionary<string, string>
                    {
                        ["apns-expiration"] = now.AddSeconds(ttlSeconds).ToUnixTimeSeconds().ToString(),
                        ["apns-priority"] = "10",
                        ["apns-push-type"] = "alert"
                    },
                    payload = new Dictionary<string, object?>
                    {
                        ["aps"] = new Dictionary<string, object?>
                        {
                            ["alert"] = new { title = content.Title, body = content.Body },
                            ["sound"] = "default",
                            ["thread-id"] = content.Tag
                        }
                    }
                }
            },
            _ => new Dictionary<string, object?>
            {
                ["token"] = fcmToken,
                ["webpush"] = new
                {
                    headers = new Dictionary<string, string>
                    {
                        ["TTL"] = ttlSeconds.ToString()
                    }
                },
                ["data"] = data
            }
        };
    }

    // Names shared with the app, which creates these categories (nativeMessaging.ts).
    private static string AndroidChannel(PushNotificationContent content) => content switch
    {
        { KindChannels: true, Kind: "recurring-payment" } => "financialapp-bills-v1",
        { KindChannels: true, Kind: "category-limit" } => "financialapp-spending-v1",
        _ => "financialapp-alerts-v2"
    };

    // FCM can return the same HTTP status for a bad registration token and for a bad project or
    // payload. Only the structured FcmError detail identifies a device-specific failure; treating
    // a generic 404/INVALID_ARGUMENT as a dead token would disable every valid subscription.
    internal static bool IsInvalidOrUnregistered(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("error", out var error) ||
                !error.TryGetProperty("details", out var details) ||
                details.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var detail in details.EnumerateArray())
            {
                if (!detail.TryGetProperty("@type", out var type) ||
                    type.GetString() is not string typeName ||
                    !typeName.EndsWith("google.firebase.fcm.v1.FcmError", StringComparison.Ordinal))
                {
                    continue;
                }

                if (detail.TryGetProperty("errorCode", out var errorCode) &&
                    errorCode.GetString() is string code &&
                    (code.Equals("UNREGISTERED", StringComparison.OrdinalIgnoreCase) ||
                     code.Equals("INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase) ||
                     code.Equals("SENDER_ID_MISMATCH", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // An unstructured provider/proxy error is retryable, not evidence that the device
            // registration itself is invalid.
        }

        return false;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        _scopedCredential ??= await BuildScopedCredentialAsync(cancellationToken);
        return await _scopedCredential.UnderlyingCredential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }

    private static async Task<GoogleCredential> BuildScopedCredentialAsync(CancellationToken cancellationToken)
    {
        var credential = await GoogleCredential.GetApplicationDefaultAsync(cancellationToken);
        return credential.IsCreateScopedRequired ? credential.CreateScoped(MessagingScope) : credential;
    }
}
