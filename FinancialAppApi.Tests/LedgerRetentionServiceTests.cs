using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FinancialAppApi.Tests;

public sealed class LedgerRetentionServiceTests
{
    // Retention exists to bound growth, so what it must never do is prune something a figure still
    // depends on. FX rate bars are the trap: cost basis values every trade at its own trade date,
    // so an eight-year-old trade still needs an eight-year-old rate. Pruning them would silently
    // turn a known cost basis into an unknown one, which is why only price bars are aged out.
    [Fact]
    public async Task PruneAsync_AgesOutPriceBarsAndAlertRecordsButNeverFxRates()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);

        context.AppUsers.Add(new AppUser
        {
            Id = TestHelpers.DefaultUserId,
            Username = "retention",
            NormalizedUsername = "RETENTION",
        });
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var longAgo = new DateOnly(today.Year - 9, today.Month, 3);
        var recently = today.AddDays(-3);
        context.MarketPriceBars.AddRange(
            PriceBar("stale", longAgo, "series"),
            PriceBar("month-end", longAgo.AddDays(20), "series"),
            PriceBar("fresh", recently, "series"));
        context.FxRateBars.Add(new FxRateBar
        {
            Provider = "test",
            BaseCurrency = "USD",
            QuoteCurrency = "MYR",
            MarketDate = longAgo,
            Rate = 4.2m,
        });
        context.CategoryLimitAlertEvaluations.AddRange(
            Evaluation("old", DateTime.UtcNow.AddYears(-2)),
            Evaluation("recent", DateTime.UtcNow.AddDays(-1)));
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(1, result.PriceBars);
        Assert.Equal(1, result.AlertEvaluations);

        // The recent bar survives, the old month keeps only its closing bar, and every FX rate
        // survives regardless of age.
        Assert.Equal(["fresh", "month-end"], context.MarketPriceBars.Select(bar => bar.Symbol).OrderBy(symbol => symbol).ToList());
        Assert.Single(context.FxRateBars);
        Assert.Equal(["recent"], context.CategoryLimitAlertEvaluations.IgnoreQueryFilters()
            .Select(evaluation => evaluation.Id).ToList());
    }

    [Fact]
    public async Task PruneAsync_RemovesExpiredApiTokensButNotLiveOrUnlimitedOnes()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);
        context.AppUsers.Add(new AppUser { Id = TestHelpers.DefaultUserId, Username = "retention", NormalizedUsername = "RETENTION" });
        context.PersonalApiTokens.AddRange(
            Token("expired", DateTime.UtcNow.AddDays(-1)),
            Token("live", DateTime.UtcNow.AddDays(1)),
            Token("unlimited", null));
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(1, result.ExpiredAuthRecords);
        Assert.Equal(["live", "unlimited"], context.PersonalApiTokens.IgnoreQueryFilters().Select(token => token.Name).OrderBy(name => name).ToList());

        static PersonalApiToken Token(string name, DateTime? expiresAt) => new()
        {
            Id = Guid.NewGuid(), UserId = TestHelpers.DefaultUserId, Name = name, Hash = name, CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt,
        };
    }

    [Fact]
    public async Task PruneAsync_DoesNothingWhenRetentionIsDisabled()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);
        context.MarketPriceBars.Add(PriceBar("stale", DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-9)));
        await context.SaveChangesAsync();

        var result = await NewService(context, enabled: false).PruneAsync();

        Assert.Equal(0, result.Total);
        Assert.Single(context.MarketPriceBars);
    }

    // Clearing a browser's site data destroys the device id push subscriptions are keyed by, so
    // the next enrolment inserts a new row and the old one can never be matched again. Without a
    // sweep the table gained a permanent row per shred -- and both the status read and the
    // spending-alert consent mirror materialize every row for the user on each write.
    [Fact]
    public async Task PruneAsync_AgesOutDisabledPushSubscriptionsButKeepsEnabledOnes()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);

        context.AppUsers.Add(new AppUser
        {
            Id = TestHelpers.DefaultUserId,
            Username = "retention",
            NormalizedUsername = "RETENTION",
        });
        var longAgo = DateTime.UtcNow.AddYears(-2);
        context.PushSubscriptions.AddRange(
            Subscription("abandoned", "device-a", enabled: false, updatedAt: longAgo),
            // Enabled is a live device however long ago it last changed: a phone that simply had
            // nothing to be notified about must not be unsubscribed behind the user's back.
            Subscription("live-but-quiet", "device-b", enabled: true, updatedAt: longAgo),
            Subscription("recently-off", "device-c", enabled: false, updatedAt: DateTime.UtcNow.AddDays(-2)));
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(1, result.PushSubscriptions);
        Assert.Equal(
            ["live-but-quiet", "recently-off"],
            context.PushSubscriptions.IgnoreQueryFilters().Select(s => s.Id).OrderBy(id => id).ToList());
    }

    // The soft-disable exists so the delivery ledgers' "already sent" claims stay addressable by
    // subscription id. Collecting a row out from under a surviving claim is exactly the
    // double-send it was guarding against, and the two horizons are configured independently, so
    // the sweep cannot assume the claims aged out first.
    [Fact]
    public async Task PruneAsync_KeepsDisabledPushSubscriptionStillNamedByADeliveryClaim()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);

        context.AppUsers.Add(new AppUser
        {
            Id = TestHelpers.DefaultUserId,
            Username = "retention",
            NormalizedUsername = "RETENTION",
        });
        var longAgo = DateTime.UtcNow.AddYears(-2);
        context.PushSubscriptions.AddRange(
            Subscription("claimed-by-reminder", "device-a", enabled: false, updatedAt: longAgo),
            Subscription("claimed-by-alert", "device-b", enabled: false, updatedAt: longAgo),
            Subscription("unreferenced", "device-c", enabled: false, updatedAt: longAgo));
        context.PushReminderDeliveries.Add(new PushReminderDelivery
        {
            Id = "reminder-claim",
            UserId = TestHelpers.DefaultUserId,
            RecurringPaymentId = "rp-1",
            OccurrenceDate = DateOnly.FromDateTime(DateTime.UtcNow),
            ActualOffsetDays = 0,
            SubscriptionId = "claimed-by-reminder",
            // Inside the notification horizon, so the claim survives this same pass.
            SentAt = DateTime.UtcNow.AddDays(-1),
        });
        // Recent enough to outlive this pass, so the claim hanging off it does too.
        context.CategoryLimitAlertEvents.Add(new CategoryLimitAlertEvent
        {
            Id = "event-1",
            UserId = TestHelpers.DefaultUserId,
            CycleKey = "2026-09",
            Title = "Groceries",
            Body = "You are close to your guide.",
            Tag = "category-limit:groceries",
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1),
        });
        context.CategoryLimitAlertDeliveries.Add(new CategoryLimitAlertDelivery
        {
            Id = "alert-claim",
            UserId = TestHelpers.DefaultUserId,
            EventId = "event-1",
            SubscriptionId = "claimed-by-alert",
            SentAt = DateTime.UtcNow.AddDays(-1),
        });
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(1, result.PushSubscriptions);
        Assert.Equal(
            ["claimed-by-alert", "claimed-by-reminder"],
            context.PushSubscriptions.IgnoreQueryFilters().Select(s => s.Id).OrderBy(id => id).ToList());
    }

    [Fact]
    public async Task PruneAsync_CollectsExpiredCachesFinishedRefreshJobsAndExpiredAuthRows()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);

        var now = DateTime.UtcNow;
        context.AppUsers.Add(new AppUser
        {
            Id = TestHelpers.DefaultUserId,
            Username = "retention",
            NormalizedUsername = "RETENTION",
        });
        context.InstrumentSearchCaches.AddRange(
            new InstrumentSearchCache { ProviderId = "test", NormalizedQuery = "expired", ExpiresAt = now.AddHours(-1) },
            new InstrumentSearchCache { ProviderId = "test", NormalizedQuery = "live", ExpiresAt = now.AddHours(1) });
        context.MarketDataRefreshJobs.AddRange(
            RefreshJob("Complete", completedAt: now.AddDays(-2)),
            RefreshJob("Complete", completedAt: now.AddMinutes(-5)),
            RefreshJob("Running", completedAt: null, createdAt: now.AddDays(-30)));
        context.UserSessions.AddRange(
            Session("expired", now.AddMinutes(-1)),
            Session("live", now.AddDays(1)));
        context.WebAuthnChallenges.AddRange(
            new WebAuthnChallenge { Id = "expired", Purpose = "login", UserId = TestHelpers.DefaultUserId, ExpiresAt = now.AddMinutes(-1) },
            new WebAuthnChallenge { Id = "live", Purpose = "login", UserId = TestHelpers.DefaultUserId, ExpiresAt = now.AddMinutes(5) });
        context.PendingTwoFactors.AddRange(
            new PendingTwoFactor { Username = "expired", UserId = TestHelpers.DefaultUserId, ExpiresAt = now.AddMinutes(-1) },
            new PendingTwoFactor { Username = "live", UserId = TestHelpers.DefaultUserId, ExpiresAt = now.AddMinutes(5) });
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(1, result.SearchCacheEntries);
        Assert.Equal(1, result.RefreshJobs);
        Assert.Equal(3, result.ExpiredAuthRecords);
        Assert.Equal(["live"], context.InstrumentSearchCaches.Select(entry => entry.NormalizedQuery).ToList());
        // The in-flight job survives however old it is: a refresh resumes it.
        Assert.Equal(2, context.MarketDataRefreshJobs.IgnoreQueryFilters().Count());
        Assert.Contains(context.MarketDataRefreshJobs.IgnoreQueryFilters(), job => job.Status == "Running");
        Assert.Equal(["live"], context.UserSessions.IgnoreQueryFilters().Select(session => session.Token).ToList());
        Assert.Equal(["live"], context.WebAuthnChallenges.IgnoreQueryFilters().Select(challenge => challenge.Id).ToList());
        Assert.Equal(["live"], context.PendingTwoFactors.IgnoreQueryFilters().Select(pending => pending.Username).ToList());
    }

    private static MarketDataRefreshJob RefreshJob(string status, DateTime? completedAt, DateTime? createdAt = null) => new()
    {
        UserId = TestHelpers.DefaultUserId,
        Status = status,
        ProviderId = "test",
        CreatedAt = createdAt ?? completedAt ?? DateTime.UtcNow,
        UpdatedAt = completedAt ?? createdAt ?? DateTime.UtcNow,
        CompletedAt = completedAt,
    };

    private static UserSession Session(string token, DateTime expiresAt) => new()
    {
        Token = token,
        UserId = TestHelpers.DefaultUserId,
        Username = "retention",
        CreatedAt = expiresAt.AddDays(-7),
        ExpiresAt = expiresAt,
    };

    private static PushSubscription Subscription(string id, string deviceId, bool enabled, DateTime updatedAt) => new()
    {
        Id = id,
        UserId = TestHelpers.DefaultUserId,
        DeviceId = deviceId,
        FcmToken = enabled ? "token" : string.Empty,
        Enabled = enabled,
        BillRemindersEnabled = enabled,
        CategoryAlertsEnabled = false,
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
    };

    private static AppDbContext NewContext(SqliteConnection connection)
    {
        var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        context.SetCurrentUser(TestHelpers.DefaultUserId);
        return context;
    }

    private static LedgerRetentionService NewService(AppDbContext context, bool enabled = true)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Retention:Enabled"] = enabled ? "true" : "false",
                ["Financial:TimeZoneId"] = "UTC",
            })
            .Build();
        return new LedgerRetentionService(
            context,
            new LedgerRetentionPolicy(configuration),
            new FinancialClock(configuration));
    }

    // Old daily prices thin to the last bar of each month, never to nothing: year-by-year history
    // and a snapshot rebuild after a backdated edit both value a month-end, decades back.
    [Fact]
    public async Task PruneAsync_KeepsTheLastBarOfEveryOldMonthPerSeries()
    {
        await using var connection = TestHelpers.NewSqliteConnection();
        await using var context = NewContext(connection);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var march = new DateOnly(today.Year - 10, 3, 1);
        context.MarketPriceBars.AddRange(
            PriceBar("a-mar-03", march.AddDays(2), "a"),
            PriceBar("a-mar-15", march.AddDays(14), "a"),
            PriceBar("a-mar-28", march.AddDays(27), "a"),
            PriceBar("a-apr-02", march.AddMonths(1).AddDays(1), "a"),
            PriceBar("b-mar-03", march.AddDays(2), "b"),
            PriceBar("b-mar-10", march.AddDays(9), "b"),
            PriceBar("a-recent-1", today.AddDays(-4), "a"),
            PriceBar("a-recent-2", today.AddDays(-3), "a"));
        await context.SaveChangesAsync();

        var result = await NewService(context).PruneAsync();

        Assert.Equal(3, result.PriceBars);
        Assert.Equal(
            ["a-apr-02", "a-mar-28", "a-recent-1", "a-recent-2", "b-mar-10"],
            context.MarketPriceBars.Select(bar => bar.Symbol).OrderBy(symbol => symbol).ToList());
    }

    private static MarketPriceBar PriceBar(string symbol, DateOnly date, string? series = null) => new()
    {
        Provider = "test",
        ExternalInstrumentId = series ?? symbol,
        Symbol = symbol,
        MarketDate = date,
        Close = 10m,
    };

    private static CategoryLimitAlertEvaluation Evaluation(string id, DateTime createdAt) => new()
    {
        Id = id,
        UserId = TestHelpers.DefaultUserId,
        CreatedAt = createdAt,
    };
}
