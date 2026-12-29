using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FinancialAppApi.Database;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using FinancialAppApi.Diagnostics;
using FinancialAppApi.Services.Documents;
using FinancialAppApi.Services.Investments;
using FinancialAppApi.Filters;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApiInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddControllers(options => options.Filters.Add<RefreshSlicesResultFilter>()).AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        services.AddMemoryCache();

        // Swagger UI is only mapped in Development (Program.cs); skip the generator's
        // assembly load + ApiExplorer model build on production cold starts.
        if (environment.IsDevelopment())
        {
            services.AddEndpointsApiExplorer();
            services.AddSwaggerGen();
        }

        // Development only, and the console exporter is the reason: it is the only exporter this
        // app has. Registering the SDK outside Development installed ActivityListeners and meter
        // subscriptions that made the instrumentation record spans and measurements on every
        // request, then dropped all of them -- cold-start assembly loading and steady-state
        // overhead for data nobody could read. The Telemetry.* call sites stay unconditional:
        // ActivitySource.StartActivity returns null and instrument writes are no-ops when nothing
        // is listening, so they cost effectively nothing here. Wire a real exporter (Cloud Trace,
        // OTLP) into this branch's condition before relying on production traces.
        if (environment.IsDevelopment())
        {
            services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService(Telemetry.ServiceName))
                .WithTracing(tracing => tracing
                    .AddSource(Telemetry.ServiceName)
                    .AddAspNetCoreInstrumentation()
                    .AddEntityFrameworkCoreInstrumentation(options =>
                    {
                        // SQL text can reveal schema and query intent. Aggregate durations and
                        // counts are recorded by PerformanceDbCommandInterceptor instead.
                        options.SetDbStatementForText = false;
                    })
                    .AddConsoleExporter())
                .WithMetrics(metrics => metrics
                    .AddMeter(Telemetry.ServiceName)
                    .AddAspNetCoreInstrumentation()
                    .AddConsoleExporter());
        }

        services.AddHealthChecks();

        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json"]);
        });
        // Fastest, deliberately and measured. Raising Brotli to Optimal was evaluated on a
        // representative ledger payload (85 kB of JSON): Fastest produced 3.85 kB and Optimal
        // 3.84 kB — no meaningful size reduction — for roughly double the compression CPU.
        // This API's JSON is repetitive enough that the cheapest quality already gets ~95% of
        // the way, and CPU is the constrained resource on Cloud Run. SmallestSize is far worse
        // still (~120 ms for the same payload). Re-measure before changing this.
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

        var corsOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? configuration.GetSection("WebAuthn:AllowedOrigins").Get<string[]>()
            ?? [];
        services.AddCors(options => options.AddPolicy("AllowFrontend", policy =>
        {
            if (corsOrigins.Length > 0)
            {
                policy.WithOrigins(corsOrigins)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders(AuthCookieService.CsrfHeaderName, HeaderNames.ETag, RefreshSliceNames.HeaderName)
                      .SetPreflightMaxAge(TimeSpan.FromMinutes(10))
                      .AllowCredentials();
            }
            else if (environment.IsDevelopment())
            {
                // Local dev convenience only: reflect any origin with credentials so the Vite dev
                // server (whatever port/host) can exercise cookie auth.
                policy.SetIsOriginAllowed(origin => true)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders(AuthCookieService.CsrfHeaderName, HeaderNames.ETag, RefreshSliceNames.HeaderName)
                      .SetPreflightMaxAge(TimeSpan.FromMinutes(10))
                      .AllowCredentials();
            }
            else
            {
                // Outside Development an empty origin list is a misconfiguration. Never combine a
                // reflected origin with AllowCredentials in production — that would defeat CSRF/CORS
                // for cookie-authenticated requests. Allow anonymous cross-origin reads only.
                policy.SetIsOriginAllowed(origin => true)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders(RefreshSliceNames.HeaderName);
            }
        }));

        return services;
    }

    public static IServiceCollection AddAiServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var requestsPerMinute = configuration.GetValue("Ai:RequestsPerMinute", 20);
        // OCR receipt scans each trigger a vision call (pricier than a chat turn) and upload the
        // image to object storage, so cap them harder than chat by default.
        var ocrRequestsPerMinute = configuration.GetValue("Ocr:RequestsPerMinute", 10);
        var passwordVerificationRequestsPerMinute =
            configuration.GetValue("Auth:PasswordVerificationRequestsPerMinute", 30);
        var authenticationRequestsPerMinute =
            configuration.GetValue("Auth:AuthenticationRequestsPerMinute", 20);
        var documentRequestsPerMinute =
            configuration.GetValue("Documents:RequestsPerMinute", 60);
        services.AddRateLimiter(options =>
        {
            static string PartitionKeyFor(HttpContext httpContext)
            {
                var authorization = httpContext.Request.Headers.Authorization.ToString();
                if (!string.IsNullOrWhiteSpace(authorization)) return authorization;
                // Web PWA clients authenticate with a cookie and send no Authorization
                // header. Falling through to RemoteIpAddress would put every one of them
                // behind the Vercel proxy -> Cloud Run into a single shared bucket, so one
                // user's chat session would rate-limit everybody else.
                var sessionCookie = httpContext.Request.Cookies[AuthCookieService.AuthCookieName];
                if (!string.IsNullOrWhiteSpace(sessionCookie)) return "cookie:" + sessionCookie;
                return httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
            }

            options.AddPolicy("ai", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(PartitionKeyFor(httpContext), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, requestsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));

            // Category suggestions, description cleanup and cleanup review each cost a provider
            // call too, so they need a ceiling of their own -- and their own partition, so a
            // form-filling burst cannot drain the chat window or the other way round.
            options.AddPolicy("ai-assist", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter("ai-assist:" + PartitionKeyFor(httpContext), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, requestsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));

            // Partition on "ocr:"+key so an OCR burst doesn't consume the same window as chat.
            options.AddPolicy("ocr", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter("ocr:" + PartitionKeyFor(httpContext), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, ocrRequestsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));

            options.AddPolicy("documents", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter("documents:" + PartitionKeyFor(httpContext), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, documentRequestsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));

            options.AddPolicy("password-verification", httpContext =>
            {
                var partitionKey = httpContext.Request.TryGetBearerToken(out var token) == BearerTokenResult.Ok
                    ? token
                    : httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                return RateLimitPartition.GetFixedWindowLimiter(
                    "password-verification:" + partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Math.Max(1, passwordVerificationRequestsPerMinute),
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });

            options.AddPolicy("authentication", httpContext =>
            {
                var remoteAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                var endpoint = httpContext.Request.Path.Value?.ToLowerInvariant() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    $"authentication:{endpoint}:{remoteAddress}",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Math.Max(1, authenticationRequestsPerMinute),
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });

            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                // The AI chat client expects a {reply, actions} shape even on rejection; other
                // endpoints (OCR) get a plain {message}.
                if (context.HttpContext.Request.Path.StartsWithSegments("/api/ai"))
                {
                    await context.HttpContext.Response.WriteAsJsonAsync(new
                    {
                        reply = "Ask AI is receiving too many requests. Please wait a moment and try again.",
                        actions = Array.Empty<object>()
                    }, cancellationToken);
                }
                else
                {
                    await context.HttpContext.Response.WriteAsJsonAsync(new
                    {
                        message = "Too many requests. Please wait a moment and try again."
                    }, cancellationToken);
                }
            };
        });

        // A ceiling only: AiClient gives each call its own limit, 30 seconds unless the feature asks.
        services.AddHttpClient<AiClient>(client => client.Timeout = TimeSpan.FromMinutes(3));
        services.AddHttpClient<ReceiptScanTaskDispatcher>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient(GcsReceiptImageStore.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FinancialAppApi/1.0");
        });
        services.AddSingleton<IReceiptImageStore, GcsReceiptImageStore>();
        services.AddSingleton<ReceiptScanRetentionPolicy>();
        services.AddScoped<ReceiptScanProcessor>();
        services.AddScoped<ReceiptScanJobCleanupService>();
        services.AddScoped<CategoryCleanupApplier>();
        services.AddScoped<CategorySuggestionService>();
        services.AddScoped<AiConversationMemoryService>();
        services.AddScoped<AiAssistantService>();
        services.AddScoped<Services.AI.AiTransactionQueryService>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.SearchTransactionsTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetCycleSummaryTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.CompareCyclesTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetSpendingBreakdownTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetPurchasePatternTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetAccountsTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetRecurringTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetLoansTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetInvestmentsTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetGoalsAndRewardsTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetCategoryLimitsTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.GetBudgetPlanTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.ForecastLedgerBalanceTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.ForecastCashFlowTool>();
        services.AddScoped<Services.AI.Tools.IAiTool, Services.AI.Tools.AnalyzeTransactionsTool>();
        services.AddScoped<Services.AI.AiRecurringBillStatusService>();
        services.AddScoped<Services.AI.Agent.AiToolContextFactory>();
        services.AddScoped<Services.AI.Agent.AiBaselineSnapshotBuilder>();
        services.AddScoped<Services.AI.Agent.AiAgentEngine>();
        services.AddScoped<Services.AI.Agent.AiAgentServices>();
        services.AddScoped<Services.AI.AiUsageMeter>();
        services.AddScoped<Services.AI.Tools.AiToolRegistry>();
        services.AddScoped<Services.AI.Tools.AiToolExecutor>();
        services.AddScoped<Services.AI.PersonalApiToolGateway>();
        services.AddSingleton<ReceiptScanQueue>();
        services.AddHostedService<ReceiptScanBackgroundService>();
        services.AddHostedService<ReceiptScanCleanupBackgroundService>();
        services.AddSingleton<LedgerRetentionPolicy>();
        services.AddScoped<LedgerRetentionService>();
        services.AddHostedService<LedgerRetentionBackgroundService>();
        services.AddScoped<DailyMaintenanceService>();
        services.AddScoped<OcrScanJobService>();
        
        services.AddHttpClient(GcsDocumentVaultStore.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FinancialAppApi/1.0");
        });
        services.AddSingleton<IDocumentVaultStore, GcsDocumentVaultStore>();
        services.AddScoped<DocumentVaultService>();
        services.AddScoped<DocumentContentService>();
        services.AddScoped<DocumentRetentionService>();
        services.AddScoped<VaultAmountExtractor>();
        services.Configure<DocumentVaultOptions>(configuration.GetSection("DocumentVault"));
        services.Configure<ReceiptScanStorageOptions>(configuration.GetSection("ReceiptScanStorage"));

        return services;
    }

    public static IServiceCollection AddAuthServices(this IServiceCollection services)
    {
        services.AddScoped<AuthSessionService>();
        services.AddSingleton<Microsoft.AspNetCore.Identity.IPasswordHasher<string>, Microsoft.AspNetCore.Identity.PasswordHasher<string>>();
        services.AddScoped<AuthAccountService>();
        services.AddScoped<WebAuthnService>();
        services.AddSingleton<AuthCookieService>();
        services.AddSingleton<TotpService>();
        services.AddSingleton<SecretProtector>();
        services.AddScoped<RecoveryCodeService>();
        return services;
    }

    /// <summary>
    /// libpq query keys that Npgsql spells differently. Provider dashboards hand out
    /// <c>postgresql://</c> URIs in libpq spelling, so a verbatim paste of Neon's string carries
    /// <c>channel_binding=require</c> — a keyword Npgsql has (as <c>Channel Binding</c>) but does
    /// not recognise under the underscored name. Assigning it unmapped throws at startup, which is
    /// why the mapping is explicit and anything still unrecognised is dropped rather than fatal.
    /// </summary>
    private static readonly Dictionary<string, string> LibpqKeywordAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["channel_binding"] = "Channel Binding",
        ["gssencmode"] = "GSS Encryption Mode",
        ["connect_timeout"] = "Timeout",
        ["application_name"] = "Application Name",
        ["target_session_attrs"] = "Target Session Attributes",
        ["sslrootcert"] = "Root Certificate",
        ["sslcert"] = "SSL Certificate",
        ["sslkey"] = "SSL Key",
        ["sslpassword"] = "SSL Password",
    };

    private const string PoolerHostLabelSuffix = "-pooler";

    /// <summary>
    /// Accepts either Npgsql keyword form or a libpq <c>postgresql://</c> URI, and returns keyword form.
    ///
    /// When <paramref name="migrateOnly"/> is set the endpoint is rewritten to the provider's direct
    /// (non-pooled) host. Schema maintenance must not run through a transaction pooler: it holds
    /// session state across statements that the pooler is free to serve from a different backend.
    /// Neon separates the two by hostname label (<c>ep-x-pooler.…</c> vs <c>ep-x.…</c>) rather than
    /// by port, so the rewrite targets the host.
    /// </summary>
    private static string NormalizeConnectionString(string connectionString, bool migrateOnly)
    {
        if (connectionString.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) ||
            connectionString.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(connectionString);
            var userInfoParts = uri.UserInfo.Split(':', 2);
            var username = Uri.UnescapeDataString(userInfoParts[0]);
            var password = userInfoParts.Length > 1 ? Uri.UnescapeDataString(userInfoParts[1]) : "";
            var database = uri.AbsolutePath.TrimStart('/');

            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = migrateOnly ? ToDirectEndpointHost(uri.Host) : uri.Host,
                Port = uri.Port > 0 ? uri.Port : 5432,
                Database = database,
                Username = username,
                Password = password,
                SslMode = SslMode.Require
            };

            if (!string.IsNullOrEmpty(uri.Query))
            {
                var query = uri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length != 2) continue;

                    var keyword = Uri.UnescapeDataString(kv[0]);
                    var value = Uri.UnescapeDataString(kv[1]);
                    if (LibpqKeywordAliases.TryGetValue(keyword, out var npgsqlKeyword))
                    {
                        keyword = npgsqlKeyword;
                    }

                    try
                    {
                        builder[keyword] = value;
                    }
                    catch (Exception exception) when (exception is ArgumentException or FormatException)
                    {
                        // A provider-specific parameter Npgsql has no equivalent for. Dropping it keeps
                        // a pasted dashboard URL usable, and costs nothing security-wise: SSL is forced
                        // unconditionally in AddPersistence and channel binding is mapped above.
                    }
                }
            }

            return builder.ConnectionString;
        }

        if (!migrateOnly)
        {
            return connectionString;
        }

        var keywordBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(keywordBuilder.Host))
        {
            return connectionString;
        }

        keywordBuilder.Host = ToDirectEndpointHost(keywordBuilder.Host);
        return keywordBuilder.ConnectionString;
    }

    /// <summary>
    /// Maps a pooled endpoint host onto its direct equivalent by dropping the <c>-pooler</c> suffix
    /// from the first label. A host that is already direct is returned unchanged.
    /// </summary>
    private static string ToDirectEndpointHost(string host)
    {
        var firstDot = host.IndexOf('.');
        var label = firstDot < 0 ? host : host[..firstDot];
        if (!label.EndsWith(PoolerHostLabelSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return host;
        }

        var directLabel = label[..^PoolerHostLabelSuffix.Length];
        return firstDot < 0 ? directLabel : directLabel + host[firstDot..];
    }

    /// <summary>
    /// Raise the command timeout for EF migrations and seeding.
    ///
    /// Schema maintenance runs on the same <see cref="AppDbContext"/> as request traffic, so it
    /// inherits the deliberately short request-path command timeout. One index build over a large
    /// table outruns that and would abort the deploy's migrate step, so the maintenance scope gets
    /// its own ceiling. Request handling is unaffected: only this scope's connection is retimed.
    /// </summary>
    public static void UseSchemaMaintenanceCommandTimeout(this AppDbContext context, IConfiguration configuration)
    {
        context.Database.SetCommandTimeout(
            configuration.GetValue("Database:MaintenanceCommandTimeout", 600));
    }

    public static IServiceCollection AddPersistence(
        this IServiceCollection services,
        IConfiguration configuration,
        bool migrateOnly)
    {
        var rawConnectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(rawConnectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be configured.");
        }

        var connectionString = NormalizeConnectionString(rawConnectionString, migrateOnly);

        var npgsqlConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            // Bootstrap and mutation requests issue several short commands. Without pooling every
            // command opens a new remote TLS/database session, so network setup dominates the SQL
            // itself and request time grows roughly in proportion to the command count.
            Pooling = configuration.GetValue("Database:Pooling", true),
            MinPoolSize = 0,
            MaxPoolSize = configuration.GetValue("Database:MaxPoolSize", 8),
            ConnectionIdleLifetime = configuration.GetValue("Database:ConnectionIdleLifetime", 30),
            ConnectionPruningInterval = configuration.GetValue("Database:ConnectionPruningInterval", 5),
            // Cloud Run can freeze its pruning timer while an instance is idle. Lifetime is checked
            // when a pooled connector is checked out, so a connector that slept through an
            // intermediary timeout is replaced before request SQL uses it.
            ConnectionLifetime = configuration.GetValue("Database:ConnectionLifetime", 60),
            MaxAutoPrepare = 0,
            // Resetting a session on every close makes each short EF command pay another remote
            // round trip, which dominates the SQL on a request that issues several of them. The app
            // sets no session state worth discarding: advisory locks are explicitly released by
            // PostgresAdvisoryLock, and if an unlock fails that helper clears this connector from
            // the client pool rather than returning it dirty.
            NoResetOnClose = true,
            Timeout = configuration.GetValue("Database:Timeout", 5),
            CommandTimeout = configuration.GetValue("Database:CommandTimeout", 15),
            KeepAlive = configuration.GetValue("Database:KeepAlive", 0),
            TcpKeepAlive = configuration.GetValue("Database:TcpKeepAlive", false),
            TcpKeepAliveTime = configuration.GetValue("Database:TcpKeepAliveTime", 15),
            TcpKeepAliveInterval = configuration.GetValue("Database:TcpKeepAliveInterval", 5),
            SslMode = SslMode.Require,
            // Forced off rather than left at the default. Npgsql otherwise tries to negotiate GSS
            // encryption on every new physical connection, which means loading libgssapi -- absent
            // from the chiseled runtime image, so each attempt logs a library-load failure before
            // falling back. The negotiation could never succeed anyway: the database authenticates
            // with SCRAM over TLS and has no Kerberos to offer.
            GssEncryptionMode = GssEncryptionMode.Disable,
        }.ConnectionString;

        services.AddHealthChecks()
            .AddNpgSql(npgsqlConnectionString, tags: ["ready"]);

        services.AddScoped<RequestPerformanceContext>();
        services.AddScoped<PerformanceDbCommandInterceptor>();

        // Bound the retry budget explicitly. The defaults (6 retries, delays up to 30s) let a
        // wedged socket stack six full command timeouts plus backoff into one request, which is far
        // longer than any caller waits. A stale connector is replaced on the first retry, so a small
        // budget with a short ceiling recovers the real case and fails fast otherwise.
        var maxRetryCount = configuration.GetValue("Database:MaxRetryCount", 3);
        var maxRetryDelay = TimeSpan.FromSeconds(configuration.GetValue("Database:MaxRetryDelaySeconds", 1));
        services.AddDbContext<AppDbContext>((serviceProvider, options) =>
        {
            options.UseNpgsql(
                npgsqlConnectionString,
                npgsql => npgsql.EnableRetryOnFailure(maxRetryCount, maxRetryDelay, errorCodesToAdd: null));
            options.AddInterceptors(serviceProvider.GetRequiredService<PerformanceDbCommandInterceptor>());
        });
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("FinancialAppApi")
            .PersistKeysToDbContext<AppDbContext>();

        var certificateBase64 = configuration["DataProtection:CertificateBase64"];
        var certificatePath = configuration["DataProtection:CertificatePath"];
        var certificatePassword = configuration["DataProtection:CertificatePassword"];
        X509Certificate2? keyEncryptionCertificate = null;
        if (!string.IsNullOrWhiteSpace(certificateBase64))
        {
            keyEncryptionCertificate = X509CertificateLoader.LoadPkcs12(
                Convert.FromBase64String(certificateBase64),
                certificatePassword,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        else if (!string.IsNullOrWhiteSpace(certificatePath))
        {
            keyEncryptionCertificate = X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath,
                certificatePassword,
                X509KeyStorageFlags.EphemeralKeySet);
        }

        if (keyEncryptionCertificate != null)
        {
            dataProtection.ProtectKeysWithCertificate(keyEncryptionCertificate);
        }

        // Registered here because everything it warms (the EF model, the Npgsql connection, the
        // DataProtection key ring) is set up by this method. The --migrate path returns before
        // app.Run(), so hosted services never start there and no gate is needed.
        services.AddHostedService<StartupWarmupService>();

        services.AddSingleton<FinancialClock>();
        services.AddScoped<CycleBalanceService>();
        services.AddScoped<Services.Stability.StabilityPlanRevisionService>();
        services.AddScoped<Services.Stability.StabilityReloadStatusService>();
        services.AddScoped<Services.Stability.StabilityRecoveryService>();
        services.AddScoped<RecurringOccurrenceService>();
        services.AddScoped<RecurringOccurrenceLedgerService>();
        services.AddScoped<RecurringPaymentAlertService>();
        services.AddScoped<RecurringPaymentService>();
        services.AddScoped<RecurringOccurrenceSettlementService>();
        services.AddScoped<RecurringPaymentPayEarlyService>();
        services.AddScoped<Services.Forecast.CashFlowForecastService>();
        services.AddScoped<IRecurringPaymentMutationLock, RecurringPaymentMutationLock>();
        services.AddScoped<TransactionCategoryService>();
        services.AddScoped<WishlistService>();
        services.AddScoped<Services.SavingsGoals.ISharedPoolMutationLock, Services.SavingsGoals.SharedPoolMutationLock>();
        services.AddScoped<Services.SavingsGoals.SavingsGoalService>();
        services.AddScoped<Services.Loans.LoanService>();
        services.AddScoped<Services.Loans.LoanRepaymentService>();
        services.AddScoped<Services.Accounts.LedgerAccountBalanceService>();
        services.AddScoped<Services.Accounts.LedgerAccountService>();
        services.AddScoped<TransactionPersistenceService>();
        services.AddScoped<TransactionQueryService>();
        services.AddScoped<FinancialService>();
        services.AddScoped<FinancialFreshnessService>();
        services.AddScoped<PushSubscriptionService>();
        services.Configure<MarketDataOptions>(configuration.GetSection("MarketData"));
        services.AddOptions<TwelveDataMarketDataOptions>()
            .Bind(configuration.GetSection("MarketData:Providers:TwelveData"))
            .PostConfigure(options =>
            {
                // One-release compatibility for existing Cloud Run settings. New deployments use
                // MarketData__Providers__TwelveData__* exclusively.
                if (configuration["MarketData:Providers:TwelveData:Enabled"] is null)
                {
                    options.Enabled = configuration.GetValue("MarketData:Enabled", options.Enabled);
                }

                options.ApiKey ??= configuration["MarketData:TwelveDataApiKey"];
                options.BaseUrl = configuration["MarketData:Providers:TwelveData:BaseUrl"]
                    ?? configuration["MarketData:BaseUrl"]
                    ?? options.BaseUrl;
                options.RefreshCallsPerMinute = configuration.GetValue(
                    "MarketData:Providers:TwelveData:RefreshCallsPerMinute",
                    configuration.GetValue("MarketData:RefreshCallsPerMinute", options.RefreshCallsPerMinute));
                options.DailyCallCeiling = configuration.GetValue(
                    "MarketData:Providers:TwelveData:DailyCallCeiling",
                    configuration.GetValue("MarketData:DailyCallCeiling", options.DailyCallCeiling));
                options.PerUserDailyCallCeiling = configuration.GetValue(
                    "MarketData:Providers:TwelveData:PerUserDailyCallCeiling",
                    configuration.GetValue("MarketData:PerUserDailyCallCeiling", options.PerUserDailyCallCeiling));
            });
        services.AddHttpClient<TwelveDataMarketDataProvider>((serviceProvider, client) =>
        {
            var marketData = serviceProvider.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<TwelveDataMarketDataOptions>>().Value;
            client.BaseAddress = new Uri(marketData.BaseUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FinancialAppApi/1.0");
        });
        services.AddScoped(provider => new MarketDataProviderRegistration(
            provider.GetRequiredService<TwelveDataMarketDataProvider>()));
        services.AddScoped<MarketDataProviderRegistry>();
        services.AddScoped<IMarketDataProvider>(provider =>
            provider.GetRequiredService<MarketDataProviderRegistry>().ActiveProvider);
        services.AddScoped<InvestmentAccountingService>();
        services.AddScoped<InvestmentHistoryValidationService>();
        services.AddScoped<InvestmentQueryService>();
        services.AddScoped<InvestmentPortfolioService>();
        services.AddScoped<InvestmentSnapshotService>();
        services.AddScoped<InstrumentHistoryService>();
        services.AddScoped<InvestmentMarketDataService>();
        services.AddScoped<InvestmentMarketSearchService>();
        services.AddScoped<MarketDataQuotaService>();
        services.AddScoped<MarketDataCutoverService>();
        services.AddScoped<InvestmentAllocationService>();
        return services;
    }

    public static IServiceCollection AddPushServices(this IServiceCollection services)
    {
        services.AddSingleton<IGoogleIdTokenVerifier, GoogleIdTokenVerifier>();
        services.AddSingleton<IGoogleOidcTokenValidator, GoogleOidcTokenValidator>();
        services.AddHttpClient<IFcmPushSender, FcmHttpV1PushSender>(client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddScoped<CategoryLimitAlertProcessor>();
        services.AddScoped<PushDispatchService>();
        return services;
    }
}
