using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public class FinancialServiceTests
{
    [Fact]
    public async Task GetWalletBalanceAsync_ReturnsCurrentCycleWalletBalance()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(new Transaction
        {
            Id = "tx-1",
            Date = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc),
            Description = "Reward",
            Category = "Other",
            LedgerCategory = "Rewards",
            Amount = 50m
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var response = await service.GetWalletBalanceAsync();

        var totalBalance = response.GetType().GetProperty("totalBalance")!.GetValue(response) as string;
        Assert.Equal(50m, ObfuscationHelper.Deobfuscate(totalBalance!));
    }

    [Fact]
    public async Task UpdateSettingsAsync_ClampsCycleDayAndInvalidatesCycleBalanceCache()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28 });
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 7,
            EssentialsBalance = 1m,
            GrowthBalance = 2m,
            StabilityBalance = 3m,
            RewardsBalance = 4m
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(1234.56m),
            0.50m,
            0.25m,
            0.15m,
            0.10m,
            0,
            true,
            false,
            "USD",
            StabilityOverflowRedirectOptions.RewardsOnly));

        var setting = context.FinancialSettings.Single();
        Assert.Equal(1, setting.CycleDay);
        Assert.True(setting.DarkMode);
        Assert.False(setting.HideSensitive);
        Assert.Equal(StabilityOverflowRedirectOptions.RewardsOnly, setting.StabilityOverflowRedirect);
        Assert.Empty(context.CycleBalances);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsAnUnknownRedirectButKeepsAnUnchangedLegacyOne()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28, StabilityOverflowRedirect = "Legacy text" });
        await context.SaveChangesAsync();
        var service = NewService(context);
        FinancialSettingsUpdate Update(string redirect) => new(
            ObfuscationHelper.Obfuscate(1000m), 0.50m, 0.25m, 0.15m, 0.10m, 28, null, null, "USD", redirect);

        Assert.NotNull(await service.UpdateSettingsAsync(Update("Stability 100%")));
        Assert.Equal("Legacy text", context.FinancialSettings.Single().StabilityOverflowRedirect);

        Assert.Null(await service.UpdateSettingsAsync(Update("Legacy text")));
        Assert.Null(await service.UpdateSettingsAsync(Update(StabilityOverflowRedirectOptions.EssentialsGrowth)));
        Assert.Equal(StabilityOverflowRedirectOptions.EssentialsGrowth, context.FinancialSettings.Single().StabilityOverflowRedirect);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RecordsEveryShareAndRedirectChangeInThePlanHistory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 28,
            TargetStabilityFund = 1000m,
            EssentialsAlloc = .5m,
            GrowthAlloc = .25m,
            StabilityAlloc = .15m,
            RewardsAlloc = .1m,
            StabilityOverflowRedirect = StabilityOverflowRedirectOptions.GrowthRewards,
        });
        await context.SaveChangesAsync();
        var service = NewService(context);
        FinancialSettingsUpdate Update(decimal essentials, decimal growth, string redirect) => new(
            ObfuscationHelper.Obfuscate(1000m), essentials, growth, .15m, .1m, 28, null, null, "USD", redirect);
        List<StabilityPlanRevision> History() => context.StabilityPlanRevisions
            .OrderBy(revision => revision.EffectiveAt).ThenBy(revision => revision.Id).ToList();

        Assert.Null(await service.UpdateSettingsAsync(Update(.45m, .3m, StabilityOverflowRedirectOptions.GrowthRewards)));

        var history = History();
        Assert.Equal(2, history.Count);
        Assert.Equal(DateTime.UnixEpoch, history[0].EffectiveAt);
        Assert.Equal((.5m, .25m, .15m, .1m), (history[0].EssentialsAlloc, history[0].GrowthAlloc, history[0].StabilityAlloc, history[0].RewardsAlloc));
        Assert.Equal(StabilityOverflowRedirectOptions.GrowthRewards, history[0].StabilityOverflowRedirect);
        Assert.Equal(new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc), history[1].EffectiveAt);
        Assert.Equal((.45m, .3m, .15m, .1m), (history[1].EssentialsAlloc, history[1].GrowthAlloc, history[1].StabilityAlloc, history[1].RewardsAlloc));

        Assert.Null(await service.UpdateSettingsAsync(Update(.45m, .3m, StabilityOverflowRedirectOptions.RewardsOnly)));
        Assert.Equal(StabilityOverflowRedirectOptions.RewardsOnly, History().Last().StabilityOverflowRedirect);
        Assert.Equal(3, History().Count);

        Assert.Null(await service.UpdateSettingsAsync(Update(.45m, .3m, StabilityOverflowRedirectOptions.RewardsOnly)));
        Assert.Equal(3, History().Count);
    }

    /// <summary>
    /// An offline settings change drains after salaries queued behind it were posted. Dating its
    /// revision by when the user made the change keeps those salaries on the plan they were made
    /// under, but never before the newest recorded revision or after the server's clock.
    /// </summary>
    [Fact]
    public async Task UpdateSettingsAsync_DatesAQueuedChangeWhenTheUserMadeIt()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 28, TargetStabilityFund = 1000m, EssentialsAlloc = .5m, GrowthAlloc = .25m, StabilityAlloc = .15m, RewardsAlloc = .1m,
        });
        context.StabilityPlanRevisions.Add(new StabilityPlanRevision
        {
            EffectiveAt = new DateTime(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc), TargetStabilityFund = 1000m, StabilityAlloc = .15m,
        });
        await context.SaveChangesAsync();
        var service = NewService(context);
        FinancialSettingsUpdate Update(decimal target, string effectiveAt) => new(
            ObfuscationHelper.Obfuscate(target), .5m, .25m, .15m, .1m, 28, null, null, "USD", null, effectiveAt);
        DateTime Latest() => context.StabilityPlanRevisions
            .OrderBy(revision => revision.EffectiveAt).ThenBy(revision => revision.Id).Last().EffectiveAt;

        Assert.Null(await service.UpdateSettingsAsync(Update(2000m, "2026-08-12T03:00:00.000Z")));
        Assert.Equal(new DateTime(2026, 8, 12, 3, 0, 0, DateTimeKind.Utc), Latest());

        Assert.Null(await service.UpdateSettingsAsync(Update(3000m, "2026-08-01T00:00:00.000Z")));
        Assert.Equal(new DateTime(2026, 8, 12, 3, 0, 0, DateTimeKind.Utc), Latest());
        Assert.Equal(3000m, context.StabilityPlanRevisions.OrderBy(revision => revision.Id).Last().TargetStabilityFund);

        Assert.Null(await service.UpdateSettingsAsync(Update(4000m, "2026-09-01T00:00:00.000Z")));
        Assert.Equal(new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc), Latest());
    }

    /// <summary>
    /// The queue drains in order, so anything already recorded with a later posting time came from
    /// another device or a direct action and was split by the old plan. A late-arriving change
    /// takes effect after it rather than reinterpreting money already recorded.
    /// </summary>
    [Fact]
    public async Task UpdateSettingsAsync_AQueuedChangeNeverReachesBackOverRowsAlreadyRecorded()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 28, TargetStabilityFund = 1000m, EssentialsAlloc = .5m, GrowthAlloc = .25m, StabilityAlloc = .15m, RewardsAlloc = .1m,
        });
        context.StabilityPlanRevisions.Add(new StabilityPlanRevision
        {
            EffectiveAt = new DateTime(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc), TargetStabilityFund = 1000m, StabilityAlloc = .15m,
        });
        context.Transactions.Add(new Transaction
        {
            Id = "other-device-salary",
            Date = new DateTime(2026, 8, 13, 0, 0, 0, DateTimeKind.Utc),
            PostedAt = new DateTime(2026, 8, 13, 9, 30, 0, DateTimeKind.Utc).AddTicks(4321),
            Description = "Salary",
            Category = "Salary",
            LedgerCategory = "Income",
            Amount = 1000m,
        });
        await context.SaveChangesAsync();

        Assert.Null(await NewService(context).UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(1000m), .45m, .3m, .15m, .1m, 28, null, null, "USD", null, "2026-08-12T03:00:00.000Z")));

        var latest = context.StabilityPlanRevisions.OrderBy(revision => revision.EffectiveAt).Last();
        Assert.Equal(.45m, latest.EssentialsAlloc);
        // Whole milliseconds, so the client's millisecond clock sees the same order as the server.
        Assert.Equal(new DateTime(2026, 8, 13, 9, 30, 0, 1, DateTimeKind.Utc), latest.EffectiveAt);
    }

    [Fact]
    public async Task UpdateSettingsAsync_TargetChangeInvalidatesCycleBalanceCache()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 28,
            TargetStabilityFund = 10000m,
            EssentialsAlloc = .5m,
            GrowthAlloc = .25m,
            StabilityAlloc = .15m,
            RewardsAlloc = .1m
        });
        context.CycleBalances.Add(new CycleBalance { Year = 2026, MonthIndex = 7 });
        await context.SaveChangesAsync();

        await NewService(context).UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(5000m), .5m, .25m, .15m, .1m, 28,
            null, null, "USD", null));

        Assert.Empty(context.CycleBalances);
    }

    [Fact]
    public async Task UpdateSettingsAsync_StabilityAllocationChangeInvalidatesCycleBalanceCache()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 28,
            TargetStabilityFund = 10000m,
            EssentialsAlloc = .5m,
            GrowthAlloc = .25m,
            StabilityAlloc = .15m,
            RewardsAlloc = .1m
        });
        context.CycleBalances.Add(new CycleBalance { Year = 2026, MonthIndex = 7 });
        await context.SaveChangesAsync();

        await NewService(context).UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(10000m), .45m, .25m, .2m, .1m, 28,
            null, null, "USD", null));

        Assert.Empty(context.CycleBalances);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsAllocationsThatDoNotTotalOneHundredPercent()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            EssentialsAlloc = 0.50m,
            GrowthAlloc = 0.25m,
            StabilityAlloc = 0.15m,
            RewardsAlloc = 0.10m
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var error = await service.UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(1234.56m),
            0.50m,
            0.25m,
            0.15m,
            0.20m,
            28,
            null,
            null,
            "USD",
            null));

        Assert.Equal("Income allocations must total exactly 100%.", error);
        Assert.Equal(0.10m, context.FinancialSettings.Single().RewardsAlloc);
    }

    [Fact]
    public async Task BudgetSave_IgnoresStalePreferences_AndThemeCanReturnToSystem()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var setting = new FinancialSetting { CycleDay = 28, DarkMode = true, HideSensitive = true };
        context.FinancialSettings.Add(setting);
        await context.SaveChangesAsync();

        var controller = new FinancialController(NewService(context))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = await controller.UpdateSettings(new UpdateSettingsDto
        {
            TargetStabilityFund = ObfuscationHelper.Obfuscate(1234.56m),
            EssentialsAlloc = 0.50m,
            GrowthAlloc = 0.25m,
            StabilityAlloc = 0.15m,
            RewardsAlloc = 0.10m,
            CycleDay = 28,
            DarkMode = false,
            HideSensitive = false
        });

        Assert.IsType<NoContentResult>(result);
        Assert.True(setting.HideSensitive);
        Assert.True(setting.DarkMode);

        Assert.IsType<NoContentResult>(await controller.UpdateDarkMode(new UpdateDarkModeDto { DarkMode = null }));
        Assert.Null(setting.DarkMode);
    }

    private static FinancialService NewService(AppDbContext context)
    {
        var occurrences = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        var clock = new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero)));
        return new FinancialService(
            context,
            new CycleBalanceService(context),
            new RecurringPaymentAlertService(context, occurrences, clock),
            occurrences,
            clock);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
