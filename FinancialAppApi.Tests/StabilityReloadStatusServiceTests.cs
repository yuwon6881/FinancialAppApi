using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Stability;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

public sealed class StabilityReloadStatusServiceTests
{
    [Fact]
    public async Task GetStatusMapAsync_ReturnsTheFourPerWithdrawalStates()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "first", new DateTime(2026, 7, 1), -100m, StabilityReloadIntent.Required);
        Add(context, "second", new DateTime(2026, 7, 2), -80m, StabilityReloadIntent.Required);
        Add(context, "spent", new DateTime(2026, 7, 3), -20m, StabilityReloadIntent.NotRequired);
        Add(context, "repayment", new DateTime(2026, 7, 4), 50m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();

        var statuses = await new StabilityReloadStatusService(context).GetStatusMapAsync();

        Assert.Equal(StabilityReloadStatus.PartlyRepaid, statuses["first"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, statuses["second"]);
        Assert.Equal(StabilityReloadStatus.NotRequired, statuses["spent"]);
    }

    [Fact]
    public async Task GetOpenStatusMapAsync_ReturnsOnlyStillOwingWithdrawalStatuses()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "settled", new DateTime(2026, 7, 1), -100m, StabilityReloadIntent.Required);
        Add(context, "partly", new DateTime(2026, 7, 2), -80m, StabilityReloadIntent.Required);
        Add(context, "untouched", new DateTime(2026, 7, 3), -60m, StabilityReloadIntent.Required);
        Add(context, "repayment", new DateTime(2026, 7, 4), 130m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();

        var statuses = await new StabilityReloadStatusService(context).GetOpenStatusMapAsync();

        Assert.DoesNotContain("settled", statuses.Keys);
        Assert.Equal(StabilityReloadStatus.PartlyRepaid, statuses["partly"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, statuses["untouched"]);
    }

    // A fully repaid withdrawal is carried across cycle boundaries; it must still appear once in
    // the status map (a duplicate key used to crash transaction create with HTTP 500).
    [Fact]
    public async Task RepaidWithdrawalCarriedAcrossCyclesAppearsOnceInTheStatusMap()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "repaid", new DateTime(2026, 7, 1), -100m, StabilityReloadIntent.Required);
        Add(context, "repayment", new DateTime(2026, 7, 2), 100m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        Add(context, "partly", new DateTime(2026, 8, 1), -80m, StabilityReloadIntent.Required);
        Add(context, "partial-repayment", new DateTime(2026, 9, 1), 30m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();

        var clock = ClockAt(new DateTimeOffset(2026, 9, 15, 0, 0, 0, TimeSpan.Zero));
        var service = new StabilityReloadStatusService(context, clock: clock);
        var full = await service.GetStatusMapAsync();
        Assert.Equal(StabilityReloadStatus.Complete, full["repaid"]);
        Assert.Equal(StabilityReloadStatus.PartlyRepaid, full["partly"]);

        await new CycleBalanceService(context, clock: clock).EnsureComputedThroughAsync(2026, 8, cycleDay: 1);
        var seeded = await service.GetStatusMapAsync(forTransactionIds: ["repaid", "partly"]);
        Assert.Equal(full["repaid"], seeded["repaid"]);
        Assert.Equal(full["partly"], seeded["partly"]);
        var open = await service.GetOpenStatusMapAsync();
        Assert.Equal(StabilityReloadStatus.PartlyRepaid, Assert.Single(open).Value);
    }

    // The Stability fund page counts money through the cycle it shows, so a put-back dated next cycle
    // must not already mark the withdrawal as complete in the Ledger.
    [Fact]
    public async Task APutBackDatedNextCycleDoesNotSettleABadgeYet()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "withdrawal", new DateTime(2026, 7, 5), -100m, StabilityReloadIntent.Required);
        Add(context, "next-cycle", new DateTime(2026, 8, 2), 100m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        Add(context, "planned", new DateTime(2026, 8, 3), -40m, StabilityReloadIntent.Required);
        await context.SaveChangesAsync();
        string[] ids = ["withdrawal", "planned"];

        var july = new StabilityReloadStatusService(context, clock: ClockAt(new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero)));
        var during = await july.GetStatusMapAsync(forTransactionIds: ids);
        Assert.Equal(StabilityReloadStatus.Outstanding, during["withdrawal"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, during["planned"]);
        Assert.Equal(["withdrawal"], (await july.GetOpenStatusMapAsync()).Keys);

        var august = new StabilityReloadStatusService(context, clock: ClockAt(new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero)));
        var after = await august.GetStatusMapAsync(forTransactionIds: ids);
        Assert.Equal(StabilityReloadStatus.Complete, after["withdrawal"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, after["planned"]);
    }

    // Seeding the replay from a cached cycle boundary must reach the same verdict as replaying from
    // the beginning of time. The drawdown here opens several cycles before the repayment that
    // partly discharges it, so a seeded replay only agrees if the carried withdrawals (STAB-10) are
    // reconstructed correctly across the boundary -- if the identities were lost, "second" would
    // absorb what belongs to "first".
    [Fact]
    public async Task GetStatusMapAsync_SeededFromTheCycleCacheMatchesTheFullReplay()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "first", new DateTime(2026, 2, 3), -100m, StabilityReloadIntent.Required);
        Add(context, "second", new DateTime(2026, 3, 9), -80m, StabilityReloadIntent.Required);
        // First's share for the cycle and nothing more: 100 over three cycles, to the cent above.
        Add(context, "repayment", new DateTime(2026, 8, 4), 33.34m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();

        var full = await new StabilityReloadStatusService(context).GetStatusMapAsync();

        // Warm the per-cycle cache so the next call can seed from it rather than replay everything.
        // Asking only about "second" and the repayment starts the window in March, which leaves
        // February's "first" outside it -- reachable only through what the cache carried.
        await new CycleBalanceService(context).EnsureComputedThroughAsync(2026, 12, cycleDay: 1);
        var seeded = await new StabilityReloadStatusService(context).GetStatusMapAsync(
            CancellationToken.None,
            ["second", "repayment"]);

        Assert.Equal(StabilityReloadStatus.PartlyRepaid, full["first"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, full["second"]);

        // The repayment must still land on the older obligation carried across the boundary. If the
        // identities were lost at the seed, it would discharge "second" and this would read
        // PartlyRepaid instead.
        Assert.Equal(full["second"], seeded["second"]);
    }

    [Fact]
    public async Task BackdatedDrawdownUsesTheSameCycleOrderWithAndWithoutACache()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "withdrawal", new DateTime(2026, 2, 10), -100m, StabilityReloadIntent.Required);
        var backdated = (await context.Transactions.FindAsync("withdrawal"))!;
        backdated.PostedAt = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc);
        Add(context, "repayment", new DateTime(2026, 3, 10), 100m,
            StabilityReloadIntent.Unanswered, ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();
        var clock = ClockAt(new DateTimeOffset(2026, 4, 15, 0, 0, 0, TimeSpan.Zero));

        var cold = await new StabilityReloadStatusService(context, clock: clock).GetStatusMapAsync();
        await new CycleBalanceService(context).EnsureComputedThroughAsync(2026, 3, cycleDay: 1);
        var warm = await new StabilityReloadStatusService(context, clock: clock)
            .GetStatusMapAsync(forTransactionIds: ["withdrawal"]);

        Assert.Equal(StabilityReloadStatus.Complete, cold["withdrawal"]);
        Assert.Equal(cold["withdrawal"], warm["withdrawal"]);
    }

    [Fact]
    public async Task GetStatusMapAsync_CurrentSnapshotDoesNotReapplyHistoricalTargets()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                TargetStabilityFund = 1000m,
                StabilityAlloc = 0.15m,
            },
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                TargetStabilityFund = 0m,
                StabilityAlloc = 0.15m,
            });
        Add(context, "withdrawal", new DateTime(2026, 1, 3), -100m, StabilityReloadIntent.Required);
        // This is the boundary produced after the target was disabled: the balance can now sit
        // above the old target while the explicitly carried obligation remains open.
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 7,
            StabilityBalance = 1200m,
            StabilityReloadOutstanding = 100m,
            StabilityReloadOldestDate = new DateOnly(2026, 1, 3),
            StabilityReloadObligations = StabilityReloadObligationCache.Serialize(
            [
                new ReloadObligation("withdrawal", 100m, 100m, new DateOnly(2026, 1, 3))
            ]),
        });
        await context.SaveChangesAsync();
        var clock = ClockAt(new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero));

        var statuses = await new StabilityReloadStatusService(context, clock: clock).GetStatusMapAsync(
            CancellationToken.None,
            ["withdrawal"]);

        Assert.Equal(StabilityReloadStatus.Outstanding, statuses["withdrawal"]);
    }

    [Fact]
    public async Task GetStatusMapAsync_DoesNotReopenAWithdrawalAfterATargetIncrease()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 1000m);
        Add(context, "opening", new DateTime(2026, 7, 1), 900m, StabilityReloadIntent.Unanswered);
        Add(context, "withdrawal", new DateTime(2026, 7, 1, 1, 0, 0), -100m, StabilityReloadIntent.Required);
        Add(context, "refill", new DateTime(2026, 7, 2), 200m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        context.StabilityPlanRevisions.Add(new StabilityPlanRevision
        {
            EffectiveAt = new DateTime(2026, 7, 3, 0, 0, 0, DateTimeKind.Utc),
            TargetStabilityFund = 2000m,
            StabilityAlloc = 0.15m,
        });
        await context.SaveChangesAsync();

        var statuses = await new StabilityReloadStatusService(context).GetStatusMapAsync();

        Assert.Equal(StabilityReloadStatus.Complete, statuses["withdrawal"]);
    }

    [Fact]
    public async Task GetStatusMapAsync_BalanceCorrectionGetsNoStatusEntry()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 1000m);
        Add(context, "correction", new DateTime(2026, 7, 1), -100m, StabilityReloadIntent.Required, isAccountBalanceAdjustment: true);
        await context.SaveChangesAsync();

        var statuses = await new StabilityReloadStatusService(context).GetStatusMapAsync();

        Assert.False(statuses.ContainsKey("correction"));
    }

    /// <summary>
    /// The per-row status map and the dashboard's reported totals are produced by two different
    /// replays -- this one from the whole history, the dashboard's from the cycle cache -- and they
    /// have to agree about which drawdowns are settled. A divergence between two replays of this
    /// ledger is the worst money bug the app has had, and RebuildStabilityReloadCache exists
    /// because it was persisted before anyone noticed.
    /// </summary>
    [Fact]
    public async Task GetStatusMapAsync_AgreesWithTheReportedTotalsAboutWhatIsSettled()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedSetting(context, target: 0m);
        Add(context, "settled", new DateTime(2026, 7, 1), -100m, StabilityReloadIntent.Required);
        Add(context, "partly", new DateTime(2026, 7, 2), -80m, StabilityReloadIntent.Required);
        Add(context, "untouched", new DateTime(2026, 7, 3), -60m, StabilityReloadIntent.Required);
        Add(context, "spent", new DateTime(2026, 7, 3, 1, 0, 0), -20m, StabilityReloadIntent.NotRequired);
        Add(context, "repayment", new DateTime(2026, 7, 4), 130m, StabilityReloadIntent.Unanswered,
            ledgerCategory: "Transfer:Growth->Stability");
        await context.SaveChangesAsync();

        var statuses = await new StabilityReloadStatusService(context).GetStatusMapAsync();
        var transactions = context.Transactions.ToList();
        var replay = StabilityReloadLedger.Replay(
            new ReloadState(0m, null, 0m, 0m),
            openingBalance: 0m,
            target: 0m,
            StabilityReloadLedger.DescribeAll(transactions));
        var obligations = replay.Obligations!.ToDictionary(item => item.TransactionId);

        Assert.Equal(StabilityReloadStatus.Complete, statuses["settled"]);
        Assert.Equal(StabilityReloadStatus.PartlyRepaid, statuses["partly"]);
        Assert.Equal(StabilityReloadStatus.Outstanding, statuses["untouched"]);

        // Nothing the map calls complete may contribute to the reported ask.
        foreach (var (id, status) in statuses.Where(entry => entry.Value == StabilityReloadStatus.Complete))
        {
            Assert.Equal(0m, obligations[id].RemainingAmount);
        }

        // And what the map still shows as owing is exactly what the totals report.
        var owedByStatus = statuses
            .Where(entry => entry.Value is StabilityReloadStatus.Outstanding or StabilityReloadStatus.PartlyRepaid)
            .Sum(entry => obligations[entry.Key].RemainingAmount);
        Assert.Equal(replay.Outstanding, owedByStatus);
        Assert.Equal(replay.Outstanding, replay.OpenMarkedTotal - replay.OpenRepaidTotal);
        Assert.Equal(140m, replay.OpenMarkedTotal);
        Assert.Equal(30m, replay.OpenRepaidTotal);
    }

    private static FinancialSetting SeedSetting(AppDbContext context, decimal target)
    {
        var setting = new FinancialSetting
        {
            TargetStabilityFund = target,
            StabilityAlloc = 0.15m,
            EssentialsAlloc = 0.50m,
            GrowthAlloc = 0.25m,
            RewardsAlloc = 0.10m,
            CycleDay = 1,
        };
        context.FinancialSettings.Add(setting);
        return setting;
    }

    private static void Add(
        AppDbContext context,
        string id,
        DateTime date,
        decimal amount,
        string intent,
        string ledgerCategory = "Stability",
        bool isAccountBalanceAdjustment = false) =>
        context.Transactions.Add(new Transaction
        {
            Id = id,
            Date = DateTime.SpecifyKind(date, DateTimeKind.Utc),
            PostedAt = DateTime.SpecifyKind(date, DateTimeKind.Utc),
            Description = id,
            Category = isAccountBalanceAdjustment ? "Adjustment" : "Other",
            LedgerCategory = ledgerCategory,
            Amount = amount,
            StabilityReloadIntent = intent,
            IsAccountBalanceAdjustment = isAccountBalanceAdjustment,
        });

    private static FinancialClock ClockAt(DateTimeOffset utcNow) => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTimeProvider(utcNow));

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
