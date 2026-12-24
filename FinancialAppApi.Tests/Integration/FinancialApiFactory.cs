using FinancialAppApi.Database;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using FinancialAppApi.Services.Documents;

namespace FinancialAppApi.Tests.Integration;

/// <summary>
/// Boots the real API (Program.cs, full middleware pipeline, routing, JSON serialization,
/// custom bearer-token auth) but swaps PostgreSQL for an isolated EF Core InMemory store and
/// removes background workers so no test ever reaches OpenAI or races background loops.
///
/// Designed to be shared per test class via <c>IClassFixture&lt;FinancialApiFactory&gt;</c>:
/// calling <see cref="ResetForTest"/> before each test swaps in a fresh empty
/// <see cref="InMemoryDatabaseRoot"/> and clears test doubles/caches without rebooting the host.
/// </summary>
public sealed class FinancialApiFactory : WebApplicationFactory<Program>
{
    private InMemoryDatabaseRoot _databaseRoot = new();
    private string? _lastAiRequestBody;
    private readonly FakeReceiptImageStore _receiptImageStore = new();
    private readonly FakeDocumentVaultStore _documentVaultStore = new();

    /// <summary>
    /// Every test in a class shares one host and therefore one anonymous rate-limit window. Tests
    /// that prove the shipped limits build their own host with this set.
    /// </summary>
    public bool UseShippedRateLimits { get; init; }

    /// <summary>The most recent prompt sent to the AI provider by this test host.</summary>
    public string? LastAiRequestBody => Volatile.Read(ref _lastAiRequestBody);

    /// <summary>Resets all per-test database, cache, and test-double state on a shared host.</summary>
    public void ResetForTest()
    {
        Volatile.Write(ref _databaseRoot, new InMemoryDatabaseRoot());
        Volatile.Write(ref _lastAiRequestBody, null);
        _receiptImageStore.Reset();
        _documentVaultStore.Reset();
        if (Services.GetService<IMemoryCache>() is MemoryCache memoryCache)
        {
            memoryCache.Compact(1.0);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // The default Windows Event Log provider is enabled by the Release host and requires
        // machine-level write access. Integration tests must remain runnable by unprivileged
        // developers and CI workers, so keep the test host silent and provider-independent.
        builder.ConfigureLogging(logging => logging.ClearProviders());

        // AddPersistence() throws if no connection string is present, and it runs before our
        // ConfigureTestServices override, so supply a dummy one to get past the guard.
        builder.UseSetting("ConnectionStrings:DefaultConnection",
            "Host=localhost;Database=unused;Username=unused;Password=unused");
        builder.UseSetting("OpenAiApiKey", "test-key");

        // Pin the registration cap so HTTP registration-gating tests stay deterministic
        // regardless of the shipped appsettings default (which product config may change).
        builder.UseSetting("Auth:MaxUsers", "1");

        if (!UseShippedRateLimits)
        {
            builder.UseSetting("Auth:AuthenticationRequestsPerMinute", "1000");
            builder.UseSetting("Auth:PasswordVerificationRequestsPerMinute", "1000");
        }

        builder.ConfigureTestServices(services =>
        {
            // Drop the Npgsql AppDbContext registration (options + context + pooling internals).
            var toRemove = services
                .Where(d =>
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    d.ServiceType == typeof(DbContextOptions) ||
                    d.ServiceType == typeof(AppDbContext) ||
                    (d.ServiceType.FullName?.Contains("DbContextOptions") ?? false))
                .ToList();
            foreach (var descriptor in toRemove)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseInMemoryDatabase("it-db", Volatile.Read(ref _databaseRoot))
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
            });

            var hasherRegistrations = services
                .Where(d => d.ServiceType == typeof(IPasswordHasher<string>))
                .ToList();
            foreach (var descriptor in hasherRegistrations)
            {
                services.Remove(descriptor);
            }
            services.AddSingleton(TestHelpers.FastPasswordHasher);

            // Keep AI endpoint tests hermetic while allowing them to inspect the exact provider
            // payload generated through the real HTTP, auth, and application-service pipeline.
            services.AddHttpClient<AiClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new CapturingAiHandler(this));

            var imageStoreRegistrations = services
                .Where(descriptor => descriptor.ServiceType == typeof(IReceiptImageStore))
                .ToList();
            foreach (var descriptor in imageStoreRegistrations)
            {
                services.Remove(descriptor);
            }
            services.AddSingleton<IReceiptImageStore>(_receiptImageStore);

            var vaultStoreRegistrations = services
                .Where(descriptor => descriptor.ServiceType == typeof(IDocumentVaultStore))
                .ToList();
            foreach (var descriptor in vaultStoreRegistrations)
            {
                services.Remove(descriptor);
            }
            services.AddSingleton<IDocumentVaultStore>(_documentVaultStore);

            // Remove background hosted services so tests stay hermetic and never race periodic
            // cleanup or warmup scopes against a test's database root.
            var backgroundWorkers = services
                .Where(d =>
                    d.ServiceType == typeof(IHostedService) &&
                    (d.ImplementationType == typeof(ReceiptScanBackgroundService) ||
                     d.ImplementationType == typeof(ReceiptScanCleanupBackgroundService) ||
                     d.ImplementationType == typeof(LedgerRetentionBackgroundService) ||
                     d.ImplementationType == typeof(StartupWarmupService)))
                .ToList();
            foreach (var worker in backgroundWorkers)
            {
                services.Remove(worker);
            }
        });
    }

    /// <summary>Runs an action against a fresh DB scope (for seeding / assertions).</summary>
    public async Task WithDbContextAsync(Func<AppDbContext, Task> action)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userIds = await db.AppUsers.AsNoTracking().Select(user => user.Id).Take(2).ToListAsync();
        if (userIds.Count == 1)
        {
            db.SetCurrentUser(userIds[0]);
        }
        await action(db);
    }

    private sealed class CapturingAiHandler(FinancialApiFactory factory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            Volatile.Write(ref factory._lastAiRequestBody, requestBody);

            // Ask AI (the request that offers tools) answers in plain text; every other AI feature
            // asks for a JSON document.
            var responseBody = requestBody.Contains("\"tools\"", StringComparison.Ordinal)
                ? "{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Context received.\"}]}]}"
                : "{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"reply\\\":\\\"Context received.\\\",\\\"closeChat\\\":false,\\\"actions\\\":[]}\"}]}]}";
            // A streamed request gets the same answer as the provider's terminal SSE event.
            if (requestBody.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                var stream = $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{responseBody}}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
