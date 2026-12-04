using System.Threading.RateLimiting;

namespace FinancialAppApi.Services;

public sealed class PersonalApiAccessLimits : IDisposable
{
    private readonly PartitionedRateLimiter<string> addresses = FixedWindow(600);
    private readonly PartitionedRateLimiter<Guid> tokens = FixedWindow<Guid>(120);
    private readonly PartitionedRateLimiter<string> creation = FixedWindow(30);

    public bool AllowAddress(HttpContext http) => Allow(http, addresses, http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    public bool AllowToken(HttpContext http, Guid id) => Allow(http, tokens, id);
    public bool AllowCreation(HttpContext http, string owner) => Allow(http, creation, owner);

    private static bool Allow<T>(HttpContext http, PartitionedRateLimiter<T> limiter, T key) where T : notnull
    {
        using var lease = limiter.AttemptAcquire(key);
        if (lease.IsAcquired) return true;
        var wait = lease.TryGetMetadata(MetadataName.RetryAfter, out var delay) ? (int)Math.Ceiling(delay.TotalSeconds) : 60;
        http.Response.Headers.RetryAfter = Math.Max(1, wait).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return false;
    }

    private static PartitionedRateLimiter<string> FixedWindow(int permitLimit) => FixedWindow<string>(permitLimit);

    private static PartitionedRateLimiter<T> FixedWindow<T>(int permitLimit) where T : notnull
        => PartitionedRateLimiter.Create<T, T>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    public void Dispose()
    {
        addresses.Dispose();
        tokens.Dispose();
        creation.Dispose();
    }
}
