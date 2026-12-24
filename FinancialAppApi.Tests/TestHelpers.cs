using FinancialAppApi.Database;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace FinancialAppApi.Tests;

public static class TestHelpers
{
    public const string DefaultUserId = "test-user";

    // Single-iteration PBKDF2 for tests: preserves real ASP.NET Core Identity hash format and
    // verification semantics while avoiding ~100k-iteration CPU burn per test user/recovery code.
    public static readonly IPasswordHasher<string> FastPasswordHasher =
        new PasswordHasher<string>(Options.Create(new PasswordHasherOptions { IterationCount = 1 }));

    private static readonly object SqliteTemplateLock = new();
    private static SqliteConnection? _sqliteTemplate;

    /// <summary>
    /// Opens an isolated in-memory SQLite connection pre-populated with the EF Core schema via
    /// SQLite's native page backup, avoiding repeated 30+-table DDL runs across tests.
    /// </summary>
    public static SqliteConnection NewSqliteConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        PopulateSqliteSchema(connection);
        return connection;
    }

    /// <summary>Copies the initialized EF Core schema into an open SQLite connection.</summary>
    public static void PopulateSqliteSchema(SqliteConnection connection)
    {
        lock (SqliteTemplateLock)
        {
            if (_sqliteTemplate is null)
            {
                var template = new SqliteConnection("Data Source=:memory:");
                template.Open();
                var options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite(template)
                    .Options;
                using var context = new AppDbContext(options);
                context.Database.EnsureCreated();
                _sqliteTemplate = template;
            }

            _sqliteTemplate.BackupDatabase(connection);
        }
    }

    public static AppDbContext NewInMemoryContext(string? currentUserId = DefaultUserId)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var context = new AppDbContext(options);
        if (currentUserId != null)
        {
            context.SetCurrentUser(currentUserId);
        }
        return context;
    }

    public static readonly string[] LedgerBuckets = ["Essentials", "Growth", "Stability", "Rewards"];

    /// <summary>
    /// The account every bucket leg must name. Placement is explicit everywhere — there is no
    /// default account per bucket and no fallback — so a test that records money has to own an
    /// account first, and provisioning no longer creates any.
    /// </summary>
    public static string AccountIdFor(string bucket) => $"acct-{bucket.ToLowerInvariant()}";

    /// <summary>Adds one open account per bucket, tracked but not saved.</summary>
    public static void SeedLedgerAccounts(AppDbContext context, string userId = DefaultUserId)
    {
        foreach (var bucket in LedgerBuckets)
        {
            context.LedgerAccounts.Add(new Models.LedgerAccount
            {
                Id = AccountIdFor(bucket),
                UserId = userId,
                Name = $"{bucket} balance",
                Bucket = bucket,
                Kind = Models.LedgerAccountKind.Other,
            });
        }
    }

    public static IConfiguration NewConfiguration(params (string Key, string Value)[] overrides)
    {
        var defaults = new Dictionary<string, string?>
        {
            ["Auth:MaxFailedLoginAttempts"] = "5",
            ["Auth:LockoutMinutes"] = "15",
            ["Auth:MaxPasswordVerificationAttempts"] = "5",
            ["Auth:PasswordVerificationLockoutMinutes"] = "15",
            ["Auth:MaxSecurityQuestionRecoveryAttempts"] = "5",
            ["Auth:SecurityQuestionRecoveryLockoutMinutes"] = "15"
        };
        foreach (var (key, value) in overrides)
        {
            defaults[key] = value;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(defaults).Build();
    }

    public static Controllers.AuthController NewAuthController(
        AppDbContext context,
        IConfiguration? configuration = null)
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var authSessionService = new AuthSessionService(context);
        var controller = new Controllers.AuthController(
            new AuthAccountService(
                context,
                configuration ?? NewConfiguration(),
                new TotpService(),
                protector,
                new RecoveryCodeService(context, FastPasswordHasher),
                authSessionService,
                passwordHasher: FastPasswordHasher),
            authSessionService,
            new AuthCookieService());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return controller;
    }

    public static void SetBearerToken(Controllers.AuthController controller, string token)
    {
        controller.ControllerContext.HttpContext.Request.Headers["Authorization"] = $"Bearer {token}";
    }

    public static void SetUsername(Controllers.AuthController controller, string username)
    {
        controller.ControllerContext.HttpContext.Items["Username"] = username;
    }
}
