using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public class FinancialServiceDashboardTests
{
    // cycleDay = 1 so cycles line up exactly with calendar months, keeping the seeded dataset
    // easy to reason about. Active cycle is Jul 2026 (today's date in this test's timeline).
    private static Transaction Tx(string id, int year, int month, int day, string category, decimal amount, string ledgerCategory = "Essentials")
    {
        return new Transaction
        {
            Id = id,
            Date = new DateTime(year, month, day),
            Description = id,
            Category = category,
            LedgerCategory = ledgerCategory,
            Amount = amount
        };
    }

    [Fact]
    public async Task GetDashboardInsightsAsync_ComputesBreakdownsAndRewardsAverageFromConsolidatedRangeQueries()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jul", SelectedYear = 2026 });
        context.Transactions.AddRange(
            Tx("jan", 2026, 1, 15, "Growth", -1000000m),
            Tx("feb", 2026, 2, 15, "Hobbies", -5m),
            Tx("mar", 2026, 3, 15, "Software", -15m),
            Tx("apr", 2026, 4, 15, "Food", -200m),
            Tx("may-food", 2026, 5, 15, "Entertainment", -20m),
            Tx("may-reward", 2026, 5, 20, "Other", 10m, "Rewards"),
            Tx("jun-food", 2026, 6, 15, "Food", -50m),
            Tx("jun-reward", 2026, 6, 20, "Other", 30m, "Rewards"),
            Tx("jul", 2026, 7, 9, "Food", -100m),
            Tx("jul-reward", 2026, 7, 10, "Other", 900m, "Rewards"),
            Tx("dec", 2026, 12, 15, "Stability", -7m));
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero));

        var response = await service.GetDashboardInsightsAsync("Jul", 2026);

        var yearly = GetBreakdown(response, "yearlyCategoryBreakdown");
        Assert.Equal(
            new[] { ("Growth", 1000000m), ("Food", 350m), ("Entertainment", 20m), ("Software", 15m), ("Hobbies", 5m) },
            yearly);

        var last6 = GetBreakdown(response, "last6CategoryBreakdown");
        Assert.Equal(
            new[] { ("Food", 350m), ("Entertainment", 20m), ("Software", 15m), ("Hobbies", 5m) },
            last6);

        var last3 = GetBreakdown(response, "last3CategoryBreakdown");
        Assert.Equal(
            new[] { ("Food", 150m), ("Entertainment", 20m) },
            last3);

        var averages = GetBreakdown(response, "categoryLimitAverages");
        Assert.Contains(("Food", 83.33m), averages);
        Assert.Contains(("Growth", 166666.67m), averages);
        Assert.Contains(("Entertainment", 6.67m), averages);

        // ObfuscationHelper.Obfuscate rounds to 2dp ("0.00") when encoding, so the roundtrip
        // loses precision beyond cents -- expect the rounded value, not the exact fraction.
        var averageRaw = response.GetType().GetProperty("pastThreeMonthsRewardsAverage")!.GetValue(response) as string;
        var average = ObfuscationHelper.Deobfuscate(averageRaw!);
        Assert.Equal(13.33m, average);
        Assert.True((bool)response.GetType().GetProperty("hasRewardsHistory")!.GetValue(response)!);

        var availableYears = (System.Collections.IEnumerable)response.GetType().GetProperty("availableYears")!.GetValue(response)!;
        Assert.Equal(new[] { 2026 }, availableYears.Cast<int>().ToArray());
    }

    [Fact]
    public async Task GetDashboardInsightsAsync_DoesNotPersistSelectedPeriod()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jan", SelectedYear = 2025 });
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.GetDashboardInsightsAsync("Jul", 2026);

        var setting = context.FinancialSettings.Single();
        Assert.Equal("Jan", setting.SelectedMonth);
        Assert.Equal(2025, setting.SelectedYear);
    }

    [Theory]
    [InlineData(false, 2026)]
    [InlineData(true, 2021)]
    public async Task GetDashboardInsightsAsync_OffersYearsContainingJanuaryDatesInDecemberCycles(
        bool hasHistory, int expectedFirstYear)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 15 });
        if (hasHistory) context.Transactions.Add(Tx("first", 2022, 1, 4, "Food", -20m));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2027, 1, 4, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardInsightsAsync("Dec", 2026);

        var years = (List<int>)response.GetType().GetProperty("availableYears")!.GetValue(response)!;
        Assert.Equal(Enumerable.Range(expectedFirstYear, 2027 - expectedFirstYear + 1), years);
    }

    [Fact]
    public async Task GetDashboardInsightsAsync_CurrentYearRunsThroughCurrentCycleNotSelectedCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Mar", SelectedYear = 2026 });
        context.Transactions.AddRange(
            Tx("jan", 2026, 1, 10, "January", -10m),
            Tx("jul", 2026, 7, 10, "July", -70m),
            Tx("aug", 2026, 8, 10, "August", -80m));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardInsightsAsync("Mar", 2026);

        Assert.Equal(
            new[] { ("July", 70m), ("January", 10m) },
            GetBreakdown(response, "yearlyCategoryBreakdown"));
    }

    [Fact]
    public async Task GetDashboardInsightsAsync_CompletedYearIncludesCyclesAfterSelectedCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Mar", SelectedYear = 2025 });
        context.Transactions.AddRange(
            Tx("jan", 2025, 1, 10, "January", -10m),
            Tx("dec", 2025, 12, 10, "December", -120m),
            Tx("next-year", 2026, 1, 10, "Next year", -200m));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardInsightsAsync("Mar", 2025);

        Assert.Equal(
            new[] { ("December", 120m), ("January", 10m) },
            GetBreakdown(response, "yearlyCategoryBreakdown"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_NoLongerReturnsHistoricalInsightsFields()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(Tx("jul", 2026, 7, 9, "Food", -100m));
        await context.SaveChangesAsync();
        var service = NewService(context);

        var response = await service.GetDashboardDataAsync("Jul", 2026);
        var responseType = response.GetType();

        Assert.Null(responseType.GetProperty("last3CategoryBreakdown"));
        Assert.Null(responseType.GetProperty("last6CategoryBreakdown"));
        Assert.Null(responseType.GetProperty("yearlyCategoryBreakdown"));
        Assert.Null(responseType.GetProperty("recentTransactions"));
        Assert.Null(responseType.GetProperty("availableYears"));

        var stats = responseType.GetProperty("stats")!.GetValue(response)!;
        Assert.Null(stats.GetType().GetProperty("pastThreeMonthsRewardsAverage"));
        Assert.Null(stats.GetType().GetProperty("hasRewardsHistory"));
        Assert.Null(stats.GetType().GetProperty("essentialsPercentRemaining"));

        var monthlyBreakdown = GetBreakdown(response, "monthlyCategoryBreakdown");
        Assert.Equal(new[] { ("Food", 100m) }, monthlyBreakdown);

        var setting = context.FinancialSettings.Single();
        Assert.Equal("Jul", setting.SelectedMonth);
        Assert.Equal(2026, setting.SelectedYear);
    }

    [Fact]
    public async Task GetDashboardDataAsync_CanReadHistoricalCycleWithoutChangingSelectedPeriod()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jan", SelectedYear = 2025 });
        await context.SaveChangesAsync();

        await NewService(context).GetDashboardDataAsync("Jul", 2026, persistSelection: false);

        var setting = context.FinancialSettings.Single();
        Assert.Equal("Jan", setting.SelectedMonth);
        Assert.Equal(2025, setting.SelectedYear);
    }

    [Fact]
    public async Task GetDashboardDataAsync_ReportsStabilityTargetAtClosedCycleBoundary()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28, TargetStabilityFund = 2000m });
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision { EffectiveAt = DateTime.UnixEpoch, TargetStabilityFund = 1000m },
            new StabilityPlanRevision
            {
                // Midnight on the next cycle's first day in Kuala Lumpur.
                EffectiveAt = new DateTime(2026, 6, 27, 16, 0, 0, DateTimeKind.Utc),
                TargetStabilityFund = 2000m
            });
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero), "Asia/Kuala_Lumpur");
        var response = await service.GetDashboardDataAsync("May", 2026, persistSelection: false, summaryOnly: true);
        var stats = response.GetType().GetProperty("stats")!.GetValue(response)!;

        Assert.Equal(1000m, ObfuscationHelper.Deobfuscate(
            (string)stats.GetType().GetProperty("stabilityTargetAtCycleClose")!.GetValue(stats)!));
    }

    /// <summary>
    /// The client previews a re-saved salary's split with the plan of the salary's own time, so it
    /// needs the history the server splits with; an unrecorded share stays absent, not zero.
    /// </summary>
    [Fact]
    public async Task GetDashboardDataAsync_SendsThePlanHistoryTheServerSplitsWith()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, TargetStabilityFund = 2000m });
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision { EffectiveAt = DateTime.UnixEpoch, TargetStabilityFund = 1000m, StabilityAlloc = .3m },
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(2026, 7, 9, 18, 0, 0, DateTimeKind.Utc),
                TargetStabilityFund = 2000m,
                EssentialsAlloc = .5m,
                GrowthAlloc = .25m,
                StabilityAlloc = .15m,
                RewardsAlloc = .1m,
                StabilityOverflowRedirect = StabilityOverflowRedirectOptions.RewardsOnly,
            });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026, persistSelection: false);
        var setting = response.GetType().GetProperty("setting")!.GetValue(response)!;
        var history = (IEnumerable<Services.Stability.StabilityPlanHistoryDto>)setting.GetType()
            .GetProperty("planHistory")!.GetValue(setting)!;

        Assert.Collection(
            history,
            first =>
            {
                Assert.Equal("1970-01-01T00:00:00.000Z", first.EffectiveAt);
                Assert.Equal(1000m, ObfuscationHelper.Deobfuscate(first.Target));
                Assert.Null(first.EssentialsAlloc);
                Assert.Null(first.StabilityOverflowRedirect);
                Assert.Equal(.3m, first.StabilityAlloc);
            },
            second =>
            {
                Assert.Equal("2026-07-09T18:00:00.000Z", second.EffectiveAt);
                Assert.Equal((.5m, .25m, .15m, .1m), (second.EssentialsAlloc, second.GrowthAlloc, second.StabilityAlloc, second.RewardsAlloc));
                Assert.Equal(StabilityOverflowRedirectOptions.RewardsOnly, second.StabilityOverflowRedirect);
            });
    }

    [Fact]
    public async Task GetDashboardDataAsync_SummaryOnlyOmitsUnneededDashboardExtras()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(Tx("jul", 2026, 7, 9, "Food", -100m));
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026, persistSelection: false, summaryOnly: true);

        Assert.Empty(GetObjects(response, "trendPoints"));
        Assert.Empty(GetObjects(response, "last3TrendPoints"));
        Assert.Empty(GetObjects(response, "last6TrendPoints"));
        Assert.Empty(GetObjects(response, "pendingNotifications"));
        Assert.Equal(new[] { ("Food", 100m) }, GetBreakdown(response, "monthlyCategoryBreakdown"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ExcludesLegacyNegativeTransfersFromExpenses()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("food", 2026, 7, 9, "Food", -100m),
            Tx("legacy-transfer", 2026, 7, 10, "Transfer", -50m, "Transfer:Rewards->Growth"));
        await context.SaveChangesAsync();
        var service = NewService(context);

        var response = await service.GetDashboardDataAsync("Jul", 2026);

        Assert.Equal(new[] { ("Food", 100m) }, GetBreakdown(response, "monthlyCategoryBreakdown"));
        var stats = response.GetType().GetProperty("stats")!.GetValue(response)!;
        var expensesRaw = (string)stats.GetType().GetProperty("monthlyExpenses")!.GetValue(stats)!;
        Assert.Equal(100m, ObfuscationHelper.Deobfuscate(expensesRaw));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ExcludesAdjustmentsAndMergesCategoryCasingEverywhere()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("food-1", 2026, 7, 2, "Food", -40m),
            Tx("food-2", 2026, 7, 3, "food", -10m),
            Tx("refund", 2026, 7, 4, "Food", 5m),
            Tx("adjust-down", 2026, 7, 5, "adjustment", -200m),
            Tx("adjust-up", 2026, 7, 6, "Adjustment", 300m),
            Tx("zero", 2026, 7, 7, "Food", 0m),
            Tx("discarded", 2026, 7, 8, "Food", -500m, "Discarded"));
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);

        Assert.Equal(5m, GetStat(response, "monthlyInflow"));
        Assert.Equal(50m, GetStat(response, "monthlyExpenses"));
        Assert.Equal(new[] { ("Food", 50m) }, GetBreakdown(response, "monthlyCategoryBreakdown"));
        Assert.Equal(50m, GetCategoryAmount(GetObjects(response, "categories"), "Essentials", "spent"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_SeparatesPlannedTargetFromActualRecoveryAllocation()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 1,
            EssentialsAlloc = .5m,
            GrowthAlloc = .2m,
            StabilityAlloc = .2m,
            RewardsAlloc = .1m
        });
        context.Transactions.Add(Tx("salary", 2026, 7, 2, "Salary", 1000m, "IncomeSplit:40,20,30,10"));
        await context.SaveChangesAsync();

        var categories = GetObjects(await NewService(context).GetDashboardDataAsync("Jul", 2026), "categories");

        Assert.Equal(500m, GetCategoryAmount(categories, "Essentials", "target"));
        Assert.Equal(400m, GetCategoryAmount(categories, "Essentials", "incomeAllocated"));
        Assert.Equal(300m, GetCategoryAmount(categories, "Stability", "incomeAllocated"));
    }

    /// <summary>
    /// A cycle's planned bucket targets follow the plan each salary was posted under, so a later
    /// settings change does not rewrite what an earlier cycle was meant to set aside.
    /// </summary>
    [Fact]
    public async Task GetDashboardDataAsync_PlansEachSalaryByThePlanItWasPostedUnder()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 1, EssentialsAlloc = .5m, GrowthAlloc = .25m, StabilityAlloc = .15m, RewardsAlloc = .1m
        });
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision
            {
                EffectiveAt = DateTime.UnixEpoch, EssentialsAlloc = .2m, GrowthAlloc = .3m, StabilityAlloc = .3m, RewardsAlloc = .2m
            },
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc),
                EssentialsAlloc = .5m, GrowthAlloc = .25m, StabilityAlloc = .15m, RewardsAlloc = .1m
            });
        var before = Tx("salary-before", 2026, 7, 2, "Salary", 1000m, "Income");
        before.PostedAt = new DateTime(2026, 7, 2, 9, 0, 0, DateTimeKind.Utc);
        var after = Tx("salary-after", 2026, 7, 20, "Salary", 1000m, "Income");
        after.PostedAt = new DateTime(2026, 7, 20, 9, 0, 0, DateTimeKind.Utc);
        context.Transactions.AddRange(before, after);
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026, persistSelection: false);
        var categories = GetObjects(response, "categories");
        decimal Allocation(string name)
        {
            var category = categories.Single(item => (string)item.GetType().GetProperty("name")!.GetValue(item)! == name);
            return (decimal)category.GetType().GetProperty("allocation")!.GetValue(category)!;
        }

        Assert.Equal(700m, GetCategoryAmount(categories, "Essentials", "target"));
        Assert.Equal(550m, GetCategoryAmount(categories, "Growth", "target"));
        Assert.Equal(450m, GetCategoryAmount(categories, "Stability", "target"));
        Assert.Equal(300m, GetCategoryAmount(categories, "Rewards", "target"));
        Assert.Equal(.275m, Allocation("Growth"));
        Assert.Equal(.225m, Allocation("Stability"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_RollingGrowthTrendCrossesYearAndCarriesStableKeys()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        for (var month = 8; month <= 12; month++)
        {
            context.Transactions.Add(Tx($"growth-2026-{month}", 2026, month, 2, "Deposit", 10m, "Growth"));
        }
        context.Transactions.Add(Tx("growth-2027-1", 2027, 1, 2, "Deposit", 10m, "Growth"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jan", 2027);

        var points = GetObjects(response, "last6TrendPoints");
        Assert.Equal(
            new[] { "2026-08", "2026-09", "2026-10", "2026-11", "2026-12", "2027-01" },
            points.Select(point => (string)point.GetType().GetProperty("cycleKey")!.GetValue(point)!).ToArray());
    }

    private static (string Key, decimal Balance)[] TrendSeries(object response, string property) =>
        GetObjects(response, property)
            .Select(point => (
                (string)point.GetType().GetProperty("cycleKey")!.GetValue(point)!,
                ObfuscationHelper.Deobfuscate((string)point.GetType().GetProperty("balance")!.GetValue(point)!)))
            .ToArray();

    [Fact]
    public async Task GetDashboardDataAsync_GrowthTrendStartsAtFirstActivityWhateverCyclesWereOpenedBefore()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("first", 2026, 3, 5, "Deposit", 100m, "Growth"),
            Tx("second", 2026, 5, 5, "Deposit", 50m, "Growth"));
        await context.SaveChangesAsync();
        var clock = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);

        // Opening a cycle before any activity materializes an empty snapshot for it; that must not
        // surface as a run of zeros at the start of the chart.
        await NewService(context, clock).GetDashboardDataAsync("Jan", 2026);
        var response = await NewService(context, clock).GetDashboardDataAsync("Jun", 2026);

        Assert.Equal(
            new[] { ("2026-03", 100m), ("2026-04", 100m), ("2026-05", 150m), ("2026-06", 150m) },
            TrendSeries(response, "trendPoints"));
        Assert.Equal(
            new[] { ("2026-03", 100m), ("2026-04", 100m), ("2026-05", 150m), ("2026-06", 150m) },
            TrendSeries(response, "last6TrendPoints"));
        Assert.Equal(new[] { "2026-04", "2026-05", "2026-06" }, TrendSeries(response, "last3TrendPoints").Select(point => point.Key));
    }

    [Fact]
    public async Task GetDashboardDataAsync_TrendPointsCarryEveryBucketsBalanceAtEachCyclesEnd()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("essentials-in", 2026, 4, 2, "Deposit", 300m, "Essentials"),
            Tx("growth-in", 2026, 4, 3, "Deposit", 100m, "Growth"),
            Tx("stability-in", 2026, 5, 2, "Deposit", 80m, "Stability"),
            Tx("rewards-in", 2026, 5, 3, "Deposit", 40m, "Rewards"),
            Tx("food", 2026, 6, 4, "Food", -350m, "Essentials"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jun", 2026);

        foreach (var property in new[] { "trendPoints", "last3TrendPoints", "last6TrendPoints", "allTimeTrendPoints" })
        {
            var rows = GetObjects(response, property).Select(point =>
            {
                var balances = (IReadOnlyDictionary<string, string>)point.GetType().GetProperty("balances")!.GetValue(point)!;
                Assert.Equal(new[] { "Essentials", "Growth", "Rewards", "Stability" }, balances.Keys.Order());
                // `balance` stays the Growth one for an app that has not been updated yet.
                Assert.Equal(balances["Growth"], (string)point.GetType().GetProperty("balance")!.GetValue(point)!);
                return string.Join(" ", new[] { "Essentials", "Growth", "Stability", "Rewards" }
                    .Select(bucket => ObfuscationHelper.Deobfuscate(balances[bucket]).ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
            });
            // An overdrawn bucket keeps its real, negative balance.
            Assert.Equal(new[] { "300 100 0 0", "300 100 80 40", "-50 100 80 40" }, rows);
        }
    }

    [Fact]
    public async Task GetDashboardDataAsync_GrowthTrendIsEmptyBeforeAnyActivity()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jun", 2026);

        Assert.Empty(GetObjects(response, "trendPoints"));
        Assert.Empty(GetObjects(response, "last6TrendPoints"));
        Assert.Empty(GetObjects(response, "allTimeTrendPoints"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_FutureYearRollsTheRecentRangesBackToTodaysCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(Tx("growth", 2026, 10, 2, "Deposit", 40m, "Growth"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Mar", 2027);

        Assert.Empty(GetObjects(response, "trendPoints"));
        Assert.Equal(new[] { "2026-10", "2026-11", "2026-12" }, TrendSeries(response, "last6TrendPoints").Select(point => point.Key));
        Assert.Equal(new[] { "2026-10", "2026-11", "2026-12" }, TrendSeries(response, "allTimeTrendPoints").Select(point => point.Key));
    }

    [Fact]
    public async Task GetDashboardDataAsync_AllTimeGrowthTrendCarriesBalancesAcrossADecadeInYearEndPoints()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 25 });
        for (var year = 2015; year <= 2026; year++)
        {
            context.Transactions.Add(Tx($"growth-{year}", year, 6, 1, "Deposit", 100m, "Growth"));
        }
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);

        var allTime = TrendSeries(response, "allTimeTrendPoints");
        // One point per year-end and the selected cycle last: bounded by years, not cycles.
        Assert.Equal(
            Enumerable.Range(2015, 11).Select(year => ($"{year}-12", (year - 2014) * 100m))
                .Append(("2026-07", 1200m))
                .ToArray(),
            allTime);
        // The yearly series is the true running balance, carried in from earlier years.
        Assert.Equal(1100m, TrendSeries(response, "trendPoints").First().Balance);
    }

    [Fact]
    public async Task GetDashboardDataAsync_AllTimeGrowthTrendStaysMonthlyForAShortHistory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(Tx("growth", 2025, 11, 2, "Deposit", 10m, "Growth"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Feb", 2026);

        Assert.Equal(
            new[] { "2025-11", "2025-12", "2026-01", "2026-02" },
            TrendSeries(response, "allTimeTrendPoints").Select(point => point.Key));
    }

    [Fact]
    public async Task GetDashboardDataAsync_SplitsOddCycleVelocityWithExtraDayInFirstHalf()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("day-16", 2026, 7, 16, "Food", -10m),
            Tx("day-17", 2026, 7, 17, "Food", -20m));
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var insights = response.GetType().GetProperty("cycleSummaryInsights")!.GetValue(response)!;

        Assert.Equal(10m, GetAmount(insights, "velocityFirstHalf"));
        Assert.Equal(20m, GetAmount(insights, "velocitySecondHalf"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ReportsTrueEnvelopeSpendingWithoutIncomeOrTransfers()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.AddRange(
            Tx("income", 2026, 7, 1, "Salary", 1000m, "IncomeSplit:50,20,10,20"),
            Tx("food", 2026, 7, 9, "Food", -125m, "Essentials"),
            Tx("course", 2026, 7, 10, "Education", -40m, "Growth"),
            Tx("treat", 2026, 7, 11, "Hobbies", -25m, "Rewards"),
            Tx("transfer", 2026, 7, 12, "Transfer", -75m, "Transfer:Essentials->Rewards"));
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var categories = GetObjects(response, "categories");

        Assert.Equal(125m, GetCategoryAmount(categories, "Essentials", "spent"));
        Assert.Equal(40m, GetCategoryAmount(categories, "Growth", "spent"));
        Assert.Equal(0m, GetCategoryAmount(categories, "Stability", "spent"));
        Assert.Equal(25m, GetCategoryAmount(categories, "Rewards", "spent"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_OnlyIncludesAnnualPaymentInItsBillingMonth()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "annual",
            Name = "Insurance",
            Amount = -120m,
            Frequency = "Annually",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2024-02-20",
            NextDueDate = "2024-02-20",
            DueDate = 20,
            Active = true
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var january = await service.GetDashboardDataAsync("Jan", 2026);
        var february = await service.GetDashboardDataAsync("Feb", 2026);

        Assert.Empty(GetObjects(january, "activeRecurringPayments"));
        Assert.Single(GetObjects(february, "activeRecurringPayments"));
        Assert.Equal(10m, GetStat(january, "activeRecurringTotal"));
        Assert.Equal(10m, GetStat(february, "activeRecurringTotal"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ExcludesExpiredPaymentsFromMonthlyRecurringTotal()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "expired",
            Name = "Old subscription",
            Amount = -30m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2025-01-01",
            EndDate = "2025-12-31",
            NextDueDate = "2025-12-01",
            DueDate = 1,
            Active = true
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);

        Assert.Equal(0m, GetStat(response, "activeRecurringTotal"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_PaidOccurrenceUsesLedgerSnapshotAfterTemplateChanges()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "streaming",
            Name = "Renamed Future Plan",
            Amount = -25m,
            Frequency = "Monthly",
            Category = "Software",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-10",
            NextDueDate = "2026-01-10",
            DueDate = 10,
            Active = true
        });
        context.Transactions.Add(new Transaction
        {
            Id = "streaming-jul-payment",
            Date = new DateTime(2026, 7, 10),
            Description = "Original Plan",
            Amount = -19m,
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            RecurringPaymentId = "streaming",
            RecurringOccurrenceDate = new DateOnly(2026, 7, 10)
        });
        // The occurrence was snapshotted when it settled, before the template was renamed and
        // repriced. The dashboard must read that snapshot, not the live template.
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-streaming-20260710",
            RecurringPaymentId = "streaming",
            OccurrenceDate = new DateOnly(2026, 7, 10),
            Name = "Original Plan",
            ScheduledAmount = 19m,
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            PaymentMode = RecurringPaymentMode.Manual,
            Status = RecurringOccurrenceStatus.Paid,
            PaidDate = new DateOnly(2026, 7, 10)
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);
        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));
        var occurrenceType = occurrence.GetType();

        Assert.Equal("Original Plan", occurrenceType.GetProperty("name")!.GetValue(occurrence));
        Assert.Equal("Entertainment", occurrenceType.GetProperty("category")!.GetValue(occurrence));
        Assert.Equal("Rewards", occurrenceType.GetProperty("ledgerCategory")!.GetValue(occurrence));
        Assert.Equal("Paid", occurrenceType.GetProperty("status")!.GetValue(occurrence));
        var amountRaw = (string)occurrenceType.GetProperty("amount")!.GetValue(occurrence)!;
        Assert.Equal(19m, ObfuscationHelper.Deobfuscate(amountRaw));
    }

    [Fact]
    public async Task GetDashboardDataAsync_OccurrenceWithoutScheduledAmount_SendsNullNotZero()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "utility",
            Name = "Variable Utility",
            Amount = -30m,
            Frequency = "Monthly",
            Category = "Utilities",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-10",
            NextDueDate = "2026-07-10",
            DueDate = 10,
            Active = true
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-utility-20260710",
            RecurringPaymentId = "utility",
            OccurrenceDate = new DateOnly(2026, 7, 10),
            Name = "Variable Utility",
            ScheduledAmount = null,
            Category = "Utilities",
            LedgerCategory = "Essentials",
            PaymentMode = RecurringPaymentMode.Manual,
            Status = RecurringOccurrenceStatus.Pending
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));
        var occurrenceType = occurrence.GetType();

        // A bill with no scheduled amount is unknown, not free: a fabricated zero here stopped
        // every client `remaining ?? scheduled ?? amount` fallback before the honest state.
        Assert.Null(occurrenceType.GetProperty("amount")!.GetValue(occurrence));
        Assert.Null(occurrenceType.GetProperty("scheduledAmount")!.GetValue(occurrence));
        Assert.Null(occurrenceType.GetProperty("remainingAmount")!.GetValue(occurrence));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ScheduledOccurrence_ReportsScheduledAndRemainingAmounts()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "streaming",
            Name = "Streaming",
            Amount = -19m,
            Frequency = "Monthly",
            Category = "Entertainment",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-10",
            NextDueDate = "2026-07-10",
            DueDate = 10,
            Active = true
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-streaming-20260710",
            RecurringPaymentId = "streaming",
            OccurrenceDate = new DateOnly(2026, 7, 10),
            Name = "Streaming",
            ScheduledAmount = 19m,
            Category = "Entertainment",
            LedgerCategory = "Essentials",
            PaymentMode = RecurringPaymentMode.Manual,
            Status = RecurringOccurrenceStatus.Pending
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));
        var occurrenceType = occurrence.GetType();

        Assert.Equal(19m, ObfuscationHelper.Deobfuscate((string)occurrenceType.GetProperty("scheduledAmount")!.GetValue(occurrence)!));
        Assert.Equal(19m, ObfuscationHelper.Deobfuscate((string)occurrenceType.GetProperty("remainingAmount")!.GetValue(occurrence)!));
        Assert.Equal(0m, ObfuscationHelper.Deobfuscate((string)occurrenceType.GetProperty("paidAmount")!.GetValue(occurrence)!));
    }

    [Fact]
    public async Task GetDashboardDataAsync_DoesNotSettleOccurrenceWithDifferentTaggedDate()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "streaming",
            Name = "Streaming Plan",
            Amount = -25m,
            Frequency = "Monthly",
            Category = "Software",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-10",
            NextDueDate = "2026-01-10",
            DueDate = 10,
            Active = true
        });
        context.Transactions.Add(new Transaction
        {
            Id = "streaming-next-occurrence",
            Date = new DateTime(2026, 7, 10),
            Description = "Streaming Plan",
            Amount = -25m,
            Category = "Software",
            LedgerCategory = "Essentials",
            RecurringPaymentId = "streaming",
            RecurringOccurrenceDate = new DateOnly(2026, 8, 10)
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));

        Assert.Equal("Pending", occurrence.GetType().GetProperty("status")!.GetValue(occurrence));
        Assert.False((bool)occurrence.GetType().GetProperty("isPaid")!.GetValue(occurrence)!);
    }

    [Fact]
    public async Task GetDashboardDataAsync_KeepsPaidOccurrenceAfterSubscriptionIsDeleted()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(new Transaction
        {
            Id = "deleted-streaming-jul-payment",
            Date = new DateTime(2026, 7, 10),
            Description = "Streaming service",
            Amount = -19m,
            Category = "Entertainment",
            LedgerCategory = "Essentials",
            RecurringPaymentId = "deleted-streaming",
            RecurringOccurrenceDate = new DateOnly(2026, 7, 10)
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026);
        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));
        var occurrenceType = occurrence.GetType();

        Assert.Equal(true, occurrenceType.GetProperty("reconstructed")!.GetValue(occurrence));
        Assert.Null(occurrenceType.GetProperty("scheduledAmount")!.GetValue(occurrence));
        Assert.Equal("deleted-streaming", occurrenceType.GetProperty("recurringPaymentId")!.GetValue(occurrence));
        Assert.Equal("Streaming service", occurrenceType.GetProperty("name")!.GetValue(occurrence));
        Assert.Equal("Paid", occurrenceType.GetProperty("status")!.GetValue(occurrence));
        Assert.Equal("2026-07-10", occurrenceType.GetProperty("dueDate")!.GetValue(occurrence));
        Assert.Equal(19m, ObfuscationHelper.Deobfuscate((string)occurrenceType.GetProperty("amount")!.GetValue(occurrence)!));
    }

    [Fact]
    public async Task GetDashboardDataAsync_PayEarlyForNextCycleDoesNotOverturnThisCyclesDiscard()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "household",
            Name = "Household",
            Amount = -870m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-28",
            NextDueDate = "2026-06-28",
            DueDate = 28,
            Active = true
        });
        // The June occurrence was discarded on its due date...
        context.Transactions.Add(new Transaction
        {
            Id = "household-jun-discard",
            Date = new DateTime(2026, 6, 28),
            Description = "[Discarded] Household",
            Amount = 0,
            Category = "Bills",
            LedgerCategory = "Discarded",
            RecurringPaymentId = "household",
            RecurringOccurrenceDate = new DateOnly(2026, 6, 28)
        });
        // ...then, two days later (still within the June cycle), the user paid the next
        // (July) occurrence early. Its posting date falls in June, but it settles July.
        context.Transactions.Add(new Transaction
        {
            Id = "household-payearly",
            Date = new DateTime(2026, 6, 30),
            Description = "Household",
            Amount = -870m,
            Category = "Bills",
            LedgerCategory = "Essentials",
            RecurringPaymentId = "household",
            RecurringOccurrenceDate = new DateOnly(2026, 7, 28)
        });
        await context.SaveChangesAsync();
        // Fixed clock: viewing June first materialises every occurrence up to "today", so a
        // drifting today would change which cycles this exercises.
        var service = NewService(context, new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero));

        var june = await service.GetDashboardDataAsync("Jun", 2026);
        var july = await service.GetDashboardDataAsync("Jul", 2026);

        var juneOccurrence = Assert.Single(GetObjects(june, "activeRecurringPayments"));
        Assert.Equal("Discarded", juneOccurrence.GetType().GetProperty("status")!.GetValue(juneOccurrence));

        var julyOccurrence = Assert.Single(GetObjects(july, "activeRecurringPayments"));
        Assert.Equal("Paid", julyOccurrence.GetType().GetProperty("status")!.GetValue(julyOccurrence));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ComputesTodayPlanInsightsFromUnpaidBillsAndCurrentPace()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.Transactions.Add(Tx("food", 2026, 7, 3, "Food", -150m));
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "internet",
            Name = "Internet",
            Amount = -60m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-20",
            NextDueDate = "2026-01-20",
            DueDate = 20,
            Active = true
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);
        var insights = response.GetType().GetProperty("todayPlanInsights")!.GetValue(response)!;

        Assert.Equal(1, insights.GetType().GetProperty("unpaidRecurringCount")!.GetValue(insights));
        Assert.Equal(60m, GetAmount(insights, "unpaidRecurringTotal"));
        Assert.Equal(150m, GetAmount(insights, "nonRecurringEssentialsSpent"));
        Assert.Equal(9.38m, GetAmount(insights, "nonRecurringEssentialsDailyAverage"));
        Assert.Equal(-350.63m, GetAmount(insights, "projectedEssentialsEndingBalance"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_PausedBillStillShownButExcludedFromUnpaidTotals()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "paused-internet",
            Name = "Paused internet",
            Amount = -60m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2026-07-20",
            NextDueDate = "2026-07-20",
            DueDate = 20,
            Active = false
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-paused-internet-20260720",
            RecurringPaymentId = "paused-internet",
            OccurrenceDate = new DateOnly(2026, 7, 20),
            Name = "Paused internet",
            ScheduledAmount = 60m,
            Category = "Bills",
            LedgerCategory = "Essentials",
            Status = RecurringOccurrenceStatus.Pending,
            UserId = TestHelpers.DefaultUserId
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);
        var insights = response.GetType().GetProperty("todayPlanInsights")!.GetValue(response)!;

        var occurrence = Assert.Single(GetObjects(response, "activeRecurringPayments"));
        Assert.False((bool)occurrence.GetType().GetProperty("isActiveSchedule")!.GetValue(occurrence)!);
        Assert.Equal(0, insights.GetType().GetProperty("unpaidRecurringCount")!.GetValue(insights));
        Assert.Equal(0m, GetAmount(insights, "unpaidRecurringTotal"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_IncludesRecurringAccountShortfalls_WhenAccountBalanceIsBelowAutoDeductBill()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jul", SelectedYear = 2026 });
        var account = new LedgerAccount
        {
            Id = "acc-main",
            Name = "Checking Account",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank
        };
        context.LedgerAccounts.Add(account);
        // Seed 300 balance on acc-main
        context.Transactions.Add(new Transaction
        {
            Id = "tx-open",
            Date = new DateTime(2026, 7, 1),
            Description = "Income",
            Category = "Income",
            LedgerCategory = "Essentials",
            AccountId = "acc-main",
            Amount = 300m
        });
        // Auto-deduct bill of 1200 on July 20 (shortfall = 900)
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rec-rent",
            Name = "Rent",
            Amount = 1200m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            AccountId = "acc-main",
            PaymentMode = RecurringPaymentMode.AutoDeduct,
            StartDate = "2026-01-01",
            NextDueDate = "2026-07-20",
            DueDate = 20,
            Active = true
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 19, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);
        var shortfalls = ((IEnumerable<object>)response.GetType().GetProperty("recurringAccountShortfalls")!.GetValue(response)!)
            .ToList();

        Assert.Single(shortfalls);
        var shortfall = shortfalls[0];
        Assert.Equal("Rent", (string)shortfall.GetType().GetProperty("name")!.GetValue(shortfall)!);
        Assert.Equal(1200m, GetAmount(shortfall, "amount"));
        Assert.Equal(300m, GetAmount(shortfall, "accountBalance"));
        Assert.Equal(900m, GetAmount(shortfall, "shortfall"));
        Assert.Equal("Checking Account", (string)shortfall.GetType().GetProperty("accountName")!.GetValue(shortfall)!);
        Assert.Equal(1, (int)shortfall.GetType().GetProperty("offsetDays")!.GetValue(shortfall)!);
    }

    [Fact]
    public async Task GetDashboardDataAsync_SaysHowToUndoASkippedBill_EvenOneSkippedInALaterCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "gym", Name = "Gym", Amount = 172m, Frequency = "Monthly", Category = "Bills", LedgerCategory = "Essentials",
            StartDate = "2026-06-20", EndDate = "2026-06-20", NextDueDate = "2026-06-20", DueDate = 20, Active = true,
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-gym-20260620", RecurringPaymentId = "gym", OccurrenceDate = new DateOnly(2026, 6, 20), Name = "Gym",
            ScheduledAmount = 172m, Category = "Bills", LedgerCategory = "Essentials", Status = RecurringOccurrenceStatus.Discarded,
        });
        var marker = Tx("skip-gym", 2026, 7, 3, "Bills", 0m, "Discarded");
        marker.RecurringPaymentId = "gym";
        marker.RecurringOccurrenceDate = new DateOnly(2026, 6, 20);
        context.Transactions.Add(marker);
        await context.SaveChangesAsync();

        var june = await NewService(context, new DateTimeOffset(2026, 7, 5, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jun", 2026, persistSelection: false);

        var row = Assert.Single(GetObjects(june, "activeRecurringPayments"));
        Assert.Equal("skip-gym", row.GetType().GetProperty("skipTransactionId")!.GetValue(row));
        var skipped = Assert.Single(GetObjects(june, "skippedBills"));
        Assert.Equal("skip-gym", skipped.GetType().GetProperty("transactionId")!.GetValue(skipped));
        Assert.Empty(GetObjects(june, "pendingNotifications"));
    }

    // The cycle is 28 Dec to 27 Jan and the bill is next due 1 Feb. While the income that pays it has
    // still to arrive, a warning asks for money that is not due; within a week of it, it is useful.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(24, 0)]
    [InlineData(25, 1)]
    [InlineData(28, 1)]
    public async Task GetDashboardDataAsync_WarnsOfAShortfallOnlyThisCycleOrWithinAWeek(int dayOfJanuary, int expected)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28 });
        var accountId = TestHelpers.AccountIdFor("Essentials");
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = accountId, Name = "Checking", Bucket = "Essentials", Kind = LedgerAccountKind.Bank,
        });
        var opening = Tx("opening", 2026, 12, 29, "Income", 75m);
        opening.AccountId = accountId;
        context.Transactions.Add(opening);
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "gym", Name = "Gym", Amount = 172m, Frequency = "Monthly", Category = "Bills",
            LedgerCategory = "Essentials", AccountId = accountId, PaymentMode = RecurringPaymentMode.AutoDeduct,
            StartDate = "2027-02-01", NextDueDate = "2027-02-01", DueDate = 1, Active = true,
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2027, 1, dayOfJanuary, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jan", 2027);

        Assert.Equal(expected, GetObjects(response, "recurringAccountShortfalls").Length);
    }

    [Theory]
    [InlineData(2025)]
    [InlineData(2026)]
    public async Task GetDashboardDataAsync_UsesPaidSoFarForUpcomingBillInAnotherCycle(int selectedYear)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        var accountId = TestHelpers.AccountIdFor("Essentials");
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = accountId, Name = "Checking", Bucket = "Essentials", Kind = LedgerAccountKind.Bank,
        });
        var opening = Tx("opening", 2026, 12, 1, "Income", 300m);
        opening.AccountId = accountId;
        var partial = Tx("partial", 2026, 12, 25, "Bills", -200m);
        partial.AccountId = accountId;
        partial.RecurringPaymentId = "rent";
        partial.RecurringOccurrenceDate = new DateOnly(2027, 1, 2);
        context.Transactions.AddRange(opening, partial);
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rent", Name = "Rent", Amount = 600m, Frequency = "Monthly", Category = "Bills",
            LedgerCategory = "Essentials", AccountId = accountId, PaymentMode = RecurringPaymentMode.AutoDeduct,
            StartDate = "2026-01-02", NextDueDate = "2027-01-02", DueDate = 2, Active = true,
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-rent-20270102", RecurringPaymentId = "rent", OccurrenceDate = new DateOnly(2027, 1, 2),
            Name = "Rent", ScheduledAmount = 600m, Category = "Bills", LedgerCategory = "Essentials",
            AccountId = accountId, PaymentMode = RecurringPaymentMode.AutoDeduct,
            Status = RecurringOccurrenceStatus.PartiallyPaid,
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Dec", selectedYear);

        var shortfall = Assert.Single(GetObjects(response, "recurringAccountShortfalls"));
        Assert.Equal(400m, GetAmount(shortfall, "amount"));
        Assert.Equal(100m, GetAmount(shortfall, "accountBalance"));
        Assert.Equal(300m, GetAmount(shortfall, "shortfall"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_UsesTheGuideEffectiveForTheSelectedCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "cat-transport",
            Name = "Transport",
            Type = CategoryFlowType.Outflow
        });
        context.Transactions.Add(Tx("transport", 2026, 7, 4, "Transport", -150m));
        context.CategorySpendingGuides.AddRange(
            new CategorySpendingGuide
            {
                Id = "guide-old",
                CategoryName = "Transport",
                EffectiveFromCycleKey = "2026-06",
                LimitAmount = 100m
            },
            new CategorySpendingGuide
            {
                Id = "guide-current",
                CategoryName = "Transport",
                EffectiveFromCycleKey = "2026-07",
                LimitAmount = 400m
            },
            new CategorySpendingGuide
            {
                Id = "guide-future",
                CategoryName = "Transport",
                EffectiveFromCycleKey = "2026-08",
                LimitAmount = 50m
            });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);
        var progress = Assert.Single(GetObjects(response, "categoryLimitProgress"));

        Assert.Equal("Transport", progress.GetType().GetProperty("category")!.GetValue(progress));
        Assert.Equal(400m, GetAmount(progress, "limit"));
        Assert.Equal(150m, GetAmount(progress, "spent"));
        Assert.Equal(290.63m, GetAmount(progress, "projectedSpend"));
        Assert.Equal("OnTrack", progress.GetType().GetProperty("status")!.GetValue(progress));
    }

    [Fact]
    public async Task GetDashboardDataAsync_ExcludesCurrentInflowCategoryGuides()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "cat-salary",
            Name = "Salary",
            Type = CategoryFlowType.Inflow,
            CycleLimit = 500m
        });
        context.CategorySpendingGuides.Add(new CategorySpendingGuide
        {
            Id = "guide-salary",
            CategoryName = "Salary",
            EffectiveFromCycleKey = "2026-07",
            LimitAmount = 500m
        });
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);

        Assert.Empty(GetObjects(response, "categoryLimitProgress"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_CarriesTheEmergencyFundRecoveryBlock()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 1,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            TargetStabilityFund = 10000m
        });
        context.Transactions.AddRange(
            Tx("built-up", 2026, 4, 10, "Other", 3000m, "Stability"),
            Tx("spent", 2026, 6, 10, "Other", -900m, "Stability"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);

        var recovery = response.GetType().GetProperty("stabilityRecovery")!.GetValue(response)!;
        Assert.True((bool)recovery.GetType().GetProperty("IsActive")!.GetValue(recovery)!);
        Assert.Equal(900m, GetAmount(recovery, "OutstandingShortfall"));
        Assert.Equal(300m, GetAmount(recovery, "PaymentThisCycle"));
        Assert.Equal("due", recovery.GetType().GetProperty("Status")!.GetValue(recovery));
    }

    [Fact]
    public async Task GetDashboardDataAsync_LeavesTheRecoveryBlockInactiveForAFundThatNeverFell()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 1,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            TargetStabilityFund = 10000m
        });
        context.Transactions.Add(Tx("built-up", 2026, 4, 10, "Other", 3000m, "Stability"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jul", 2026);

        var recovery = response.GetType().GetProperty("stabilityRecovery")!.GetValue(response)!;
        Assert.False((bool)recovery.GetType().GetProperty("IsActive")!.GetValue(recovery)!);
    }

    /// <summary>
    /// summaryOnly skips EnsureComputedThroughAsync, and reload state is only trustworthy once the
    /// cycle-balance cache is complete -- so that path reports nothing rather than a
    /// figure derived from a half-built cache.
    /// </summary>
    [Fact]
    public async Task GetDashboardDataAsync_OmitsTheRecoveryBlockUnderSummaryOnly()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jul", SelectedYear = 2026 });
        await context.SaveChangesAsync();

        var response = await NewService(context).GetDashboardDataAsync("Jul", 2026, summaryOnly: true);

        Assert.Null(response.GetType().GetProperty("stabilityRecovery")!.GetValue(response));
    }

    /// <summary>
    /// The cycle recap has to say what left the fund and what is still owed, closed cycles included.
    /// It asks for the block, which completes the cache before reading the obligation.
    /// </summary>
    [Fact]
    public async Task GetDashboardDataAsync_SummaryCarriesAClosedCyclesRecoveryWhenAskedFor()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = 1,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            TargetStabilityFund = 10000m
        });
        context.Transactions.AddRange(
            Tx("built-up", 2026, 4, 10, "Other", 3000m, "Stability"),
            Tx("spent", 2026, 5, 10, "Other", -900m, "Stability"),
            Tx("put-back", 2026, 6, 12, "Other", 400m, "Stability"),
            Tx("later", 2026, 7, 3, "Other", 500m, "Stability"));
        await context.SaveChangesAsync();

        var response = await NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero))
            .GetDashboardDataAsync("Jun", 2026, persistSelection: false, summaryOnly: true, includeRecovery: true);

        var recovery = response.GetType().GetProperty("stabilityRecovery")!.GetValue(response)!;
        Assert.Equal("2026-06", recovery.GetType().GetProperty("CycleKey")!.GetValue(recovery));
        Assert.Equal(400m, GetAmount(recovery, "PutBackThisCycle"));
        // As June closed: July's put-back has not happened yet.
        Assert.Equal(500m, GetAmount(recovery, "OutstandingShortfall"));
        Assert.Equal(300m, GetAmount(recovery, "PaymentNextCycle"));
        Assert.Empty(GetObjects(response, "pendingNotifications"));
    }

    [Fact]
    public async Task GetDashboardDataAsync_MeasuresAClosedCyclesStabilityAgainstTheTargetItClosedWith()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, TargetStabilityFund = 4000m });
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision { EffectiveAt = DateTime.UnixEpoch, TargetStabilityFund = 1000m },
            new StabilityPlanRevision { EffectiveAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc), TargetStabilityFund = 4000m });
        context.Transactions.Add(Tx("built-up", 2026, 5, 10, "Other", 500m, "Stability"));
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero));

        var june = await service.GetDashboardDataAsync("Jun", 2026, persistSelection: false, summaryOnly: true);
        var july = await service.GetDashboardDataAsync("Jul", 2026, persistSelection: false, summaryOnly: true);

        Assert.Equal(1000m, GetStat(june, "stabilityTargetAtCycleClose"));
        Assert.Equal(0.5, PercentReached(june));
        Assert.Equal(0.125, PercentReached(july));

        static double PercentReached(object response)
        {
            var stats = response.GetType().GetProperty("stats")!.GetValue(response)!;
            return (double)stats.GetType().GetProperty("stabilityPercentReached")!.GetValue(stats)!;
        }
    }

    /// <summary>
    /// A recap leaves out today's account balances, so the closing ones must not depend on them.
    /// </summary>
    [Fact]
    public async Task GetDashboardDataAsync_SummaryKeepsTheClosingAccountBalances()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.LedgerAccounts.Add(new LedgerAccount { Id = "bank", Name = "Bank", Bucket = "Essentials", Kind = "Bank" });
        var may = Tx("may", 2026, 5, 10, "Other", 500m);
        var june = Tx("june", 2026, 6, 10, "Food", -120m);
        var july = Tx("july", 2026, 7, 2, "Food", -50m);
        foreach (var transaction in new[] { may, june, july }) transaction.AccountId = "bank";
        context.Transactions.AddRange(may, june, july);
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero));

        foreach (var summaryOnly in new[] { true, false })
        {
            var response = await service.GetDashboardDataAsync("Jun", 2026, persistSelection: false, summaryOnly: summaryOnly);
            var essentials = GetObjects(response, "categories")
                .Single(category => (string)category.GetType().GetProperty("name")!.GetValue(category)! == "Essentials");
            var account = Assert.Single(GetObjects(essentials, "accounts"));
            Assert.Equal(380m, GetAmount(account, "remaining"));
        }
    }

    /// <summary>
    /// The light previous-cycle answer repeats fields the dashboard already has, so it must never
    /// say anything else about the same cycle.
    /// </summary>
    [Fact]
    public async Task GetCycleComparisonAsync_AgreesWithTheDashboardForTheSameCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1, SelectedMonth = "Jul", SelectedYear = 2026 });
        context.Transactions.AddRange(
            Tx("before", 2026, 5, 31, "Food", -999m),
            Tx("salary", 2026, 6, 1, "Salary", 2000m, "IncomeSplit:50,20,20,10"),
            Tx("food", 2026, 6, 2, "Food", -40m),
            Tx("snack", 2026, 6, 3, "food", -10m),
            Tx("refund", 2026, 6, 4, "Food", 5m),
            Tx("move", 2026, 6, 5, "Transfer", 75m, "Transfer:Essentials->Growth"),
            Tx("fix", 2026, 6, 6, "Adjustment", -3m, "Rewards"),
            Tx("doctor", 2026, 6, 30, "Health", -60m, "Stability"),
            Tx("after", 2026, 7, 1, "Food", -888m));
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero));

        var comparison = await service.GetCycleComparisonAsync("Jun", 2026);
        var dashboard = await service.GetDashboardDataAsync("Jun", 2026, persistSelection: false);

        foreach (var stat in new[] { "monthlyIncome", "monthlyInflow", "monthlyExpenses" })
            Assert.Equal(GetStat(dashboard, stat), GetStat(comparison, stat));
        Assert.Equal(110m, GetStat(comparison, "monthlyExpenses"));
        Assert.Equal(GetBreakdown(dashboard, "monthlyCategoryBreakdown"), GetBreakdown(comparison, "monthlyCategoryBreakdown"));
        foreach (var bucket in new[] { "Essentials", "Growth", "Stability", "Rewards" })
            foreach (var figure in new[] { "incomeAllocated", "netChange", "spent" })
                Assert.Equal(
                    GetCategoryAmount(GetObjects(dashboard, "categories"), bucket, figure),
                    GetCategoryAmount(GetObjects(comparison, "categories"), bucket, figure));

        var setting = Assert.Single(context.FinancialSettings);
        Assert.Equal("Jul", setting.SelectedMonth);
    }

    private static (string category, decimal amount)[] GetBreakdown(object response, string propertyName)
    {
        var raw = (System.Collections.IEnumerable)response.GetType().GetProperty(propertyName)!.GetValue(response)!;
        var result = new List<(string category, decimal amount)>();
        foreach (var item in raw)
        {
            var category = (string)item.GetType().GetProperty("category")!.GetValue(item)!;
            var amountRaw = item.GetType().GetProperty("amount")!.GetValue(item) as string;
            var amount = ObfuscationHelper.Deobfuscate(amountRaw!);
            result.Add((category, amount));
        }
        return result.ToArray();
    }

    private static object[] GetObjects(object response, string propertyName) =>
        ((System.Collections.IEnumerable)response.GetType().GetProperty(propertyName)!.GetValue(response)!)
        .Cast<object>()
        .ToArray();

    private static decimal GetStat(object response, string propertyName)
    {
        var stats = response.GetType().GetProperty("stats")!.GetValue(response)!;
        var raw = (string)stats.GetType().GetProperty(propertyName)!.GetValue(stats)!;
        return ObfuscationHelper.Deobfuscate(raw);
    }

    private static decimal GetCategoryAmount(object[] categories, string name, string propertyName)
    {
        var category = categories.Single(item =>
            string.Equals((string)item.GetType().GetProperty("name")!.GetValue(item)!, name, StringComparison.Ordinal));
        var raw = (string)category.GetType().GetProperty(propertyName)!.GetValue(category)!;
        return ObfuscationHelper.Deobfuscate(raw);
    }

    private static decimal GetAmount(object value, string propertyName)
    {
        var raw = (string)value.GetType().GetProperty(propertyName)!.GetValue(value)!;
        return ObfuscationHelper.Deobfuscate(raw);
    }

    private static FinancialService NewService(AppDbContext context, DateTimeOffset? utcNow = null, string timeZone = "UTC")
    {
        var occurrences = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        var clock = utcNow.HasValue
            ? new FinancialClock(
                TestHelpers.NewConfiguration(("Financial:TimeZoneId", timeZone)),
                new FixedTimeProvider(utcNow.Value))
            : null;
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
