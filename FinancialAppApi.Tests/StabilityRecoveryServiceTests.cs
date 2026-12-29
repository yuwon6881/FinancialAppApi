using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Stability;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests;

/// <summary>
/// The EF half of emergency-fund recovery: carrying the explicit reload obligation through the
/// cycle-balance cache and keeping the income path's view of the balance honest when a salary is
/// being re-saved.
/// </summary>
public class StabilityRecoveryServiceTests
{
    private const int CycleDay = 1;

    [Fact]
    public async Task BuildAsync_PayingOffAWithdrawalDropsItsShareWithoutLendingCredit()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, 10000m);
        Add(context, "fund", new DateTime(2026, 1, 1), "Stability", 3000m);
        Add(context, "older", new DateTime(2026, 1, 4), "Stability", -300m).StabilityRepaymentCycles = 6;
        Add(context, "newer", new DateTime(2026, 2, 4), "Stability", -300m).StabilityRepaymentCycles = 3;
        Add(context, "repay", new DateTime(2026, 2, 8), "Stability", 300m, "Reimbursement");
        await context.SaveChangesAsync();

        var march = await Build(context, setting, 2026, 3, 2700m, 2700m);
        Assert.Equal(300m, Money(march.OutstandingShortfall));
        // The older withdrawal is back in full, so only the newer one's 100 share is asked for.
        Assert.Equal(100m, Money(march.PaymentThisCycle));
        Assert.Equal(100m, Money(march.DueThisCycle));
        Assert.DoesNotContain(march.OpeningObligations, item => item.TransactionId == "older");
        Assert.Equal(["newer"], march.Withdrawals.Select(item => item.TransactionId));

        // Nothing went back in March, and the missed payment is not added to April's.
        var april = await Build(context, setting, 2026, 4, 2700m, 2700m);
        Assert.Equal(100m, Money(april.PaymentThisCycle));
        Assert.Equal(3, april.EstimatedCyclesLeft);
    }

    [Fact]
    public async Task BuildAsync_GivesASecondCycleDrawdownItsOwnRecoveryCohort()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "opening", new DateTime(2026, 4, 4), "Stability", 3000m);
        Add(context, "old-drawdown", new DateTime(2026, 6, 4), "Stability", -900m);
        Add(context, "old-repayment", new DateTime(2026, 6, 20), "Stability", 300m, "Reimbursement");
        var newDrawdown = Add(context, "new-drawdown", new DateTime(2026, 7, 4), "Stability", -300m);
        var currentRepayment = Add(
            context, "current-repayment", new DateTime(2026, 7, 20), "Stability", 100m, "Reimbursement");
        await context.SaveChangesAsync();

        var recovery = await Build(
            context,
            setting,
            2026,
            7,
            opening: 2400m,
            current: 2200m,
            newDrawdown,
            currentRepayment);

        Assert.Equal(800m, Money(recovery.OutstandingShortfall));
        // June's withdrawal asks its 300 share; July's waits for next cycle. Money put back early in
        // June shortened June's withdrawal rather than banking credit.
        Assert.Equal(300m, Money(recovery.PaymentThisCycle));
        Assert.Equal(100m, Money(recovery.PutBackThisCycle));
        Assert.Equal(200m, Money(recovery.DueThisCycle));
        Assert.Equal(StabilityIouStatus.Due, recovery.Status);
        Assert.Equal(["2026-06", "2026-07"], recovery.Withdrawals.Select(item => item.OriginCycleKey));
        Assert.Equal([500m, 300m], recovery.Withdrawals.Select(item => Money(item.RemainingAmount)));
        Assert.Equal([300m, 100m], recovery.Withdrawals.Select(item => Money(item.Share)));
        Assert.Equal(400m, Money(recovery.PaymentNextCycle));
        Assert.False(recovery.IsDeferred);
    }

    [Fact]
    public async Task BuildAsync_DoesNotCarryAMissedPaymentAcrossTheYear()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "opening", new DateTime(2026, 10, 4), "Stability", 3000m);
        var first = Add(context, "first", new DateTime(2026, 11, 4), "Stability", -300m);
        first.StabilityRepaymentCycles = 3;
        Add(context, "partial", new DateTime(2026, 12, 8), "Stability", 40m, "Reimbursement");
        var second = Add(context, "second", new DateTime(2026, 12, 14), "Stability", -100m);
        second.StabilityRepaymentCycles = 2;
        var currentRepayment = Add(context, "current", new DateTime(2027, 1, 18), "Stability", 25m, "Reimbursement");
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2027, 1, 2640m, 2665m, currentRepayment);

        // December paid 40 of its 100; the missing 60 is not added to January. January asks each open
        // withdrawal's share: 100 for November's and 50 for December's.
        Assert.Equal(150m, Money(recovery.PaymentThisCycle));
        Assert.Equal(25m, Money(recovery.PutBackThisCycle));
        Assert.Equal(125m, Money(recovery.DueThisCycle));
        Assert.Equal(335m, Money(recovery.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_AsksNothingOfAFundThatHasOnlyEverGoneUp()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 800m);
        Add(context, "in-2", new DateTime(2026, 6, 4), "Stability", 700m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 1500m, current: 1500m);

        Assert.False(recovery.IsActive);
        Assert.Equal(0m, Money(recovery.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_SpreadsWhatWasSpentAcrossTheRecoveryWindow()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 3000m);
        Add(context, "out-1", new DateTime(2026, 6, 4), "Stability", -900m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2100m, current: 2100m);

        Assert.True(recovery.IsActive);
        Assert.Equal(900m, Money(recovery.OutstandingShortfall));
        Assert.Equal(900m, Money(recovery.MarkedTotal));
        // The cycle after the spending cycle is the first payment: a third of 900.
        Assert.Equal(300m, Money(recovery.PaymentThisCycle));
        Assert.Equal(300m, Money(recovery.DueThisCycle));
        Assert.Equal(3, recovery.EstimatedCyclesLeft);
        Assert.Equal("2026-09", recovery.EstimatedClearCycleKey);
        Assert.False(recovery.IsDeferred);
    }

    /// <summary>
    /// The window the client filters the ledger by starts at the exact oldest marked drawdown that
    /// is still outstanding, including any repayment made earlier in that same cycle.
    /// </summary>
    [Fact]
    public async Task BuildAsync_OpensTheWindowAfterTheFundWasLastFull()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 3000m);
        Add(context, "out-1", new DateTime(2026, 6, 4), "Stability", -900m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2100m, current: 2100m);

        Assert.Equal("2026-06-04", recovery.RecoveryFromDate);
    }

    /// <summary>
    /// A withdrawal in the cycle being viewed has no settled row of its own yet, so it has to be
    /// read straight off the ledger or the card would not appear until the cycle turned over.
    /// </summary>
    /// <summary>
    /// Marked and repaid account for exactly the money the shortfall does. FIFO repayment retires
    /// the oldest drawdown first, so the 70 on 08-06 was put back outright and leaves both figures:
    /// what is still asked back is the 676.77 less the 325 that went against it. The whole-cycle
    /// activity -- 871.77 marked, 520 back -- is a different question, and reporting it here is what
    /// let a settled drawdown keep inflating the ask.
    /// </summary>
    [Fact]
    public async Task BuildAsync_DropsADrawdownAlreadyPutBackInFull()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        var opening = Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 4706.75m);
        var medical = Add(context, "out-1", new DateTime(2026, 8, 6), "Stability", -70m);
        var roadTax = Add(context, "out-2", new DateTime(2026, 8, 9), "Stability", -125m);
        var insurance = Add(context, "out-3", new DateTime(2026, 8, 9), "Stability", -676.77m);
        var reimburse = Add(context, "in-2", new DateTime(2026, 8, 9), "Stability", 520m, "Reimbursement");
        await context.SaveChangesAsync();

        var recovery = await Build(
            context, setting, 2026, 8,
            opening: 4706.75m, current: 4354.98m,
            medical, roadTax, insurance, reimburse);

        Assert.Equal(351.77m, Money(recovery.OutstandingShortfall));
        Assert.Equal(676.77m, Money(recovery.MarkedTotal));
        Assert.Equal(325m, Money(recovery.RepaidTotal));
        Assert.Equal(
            Money(recovery.OutstandingShortfall),
            Money(recovery.MarkedTotal) - Money(recovery.RepaidTotal));
        // What went back during the cycle is a separate figure and still counts the whole 520.
        Assert.Equal(520m, Money(recovery.PutBackThisCycle));
        // The jump lands on the oldest row that still owes, which is the only row the figures cover.
        Assert.Equal("2026-08-09", recovery.RecoveryFromDate);
        Assert.NotNull(opening);
    }

    /// <summary>
    /// The cycle the money left in reports the obligation without asking for any of it back: the
    /// income for that cycle has already been split and largely spent. The card must still appear,
    /// which is why it gates on the shortfall and not on this cycle's ask.
    /// </summary>
    [Fact]
    public async Task BuildAsync_ReportsADrawdownMadeInTheCycleWithoutAskingForItYet()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 2000m);
        var thisCycle = Add(context, "out-1", new DateTime(2026, 7, 4), "Stability", -500m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2000m, current: 1500m, thisCycle);

        Assert.Equal(500m, Money(recovery.OutstandingShortfall));
        Assert.True(recovery.IsDeferred);
        Assert.Equal(StabilityIouStatus.Deferred, recovery.Status);
        Assert.Equal(0m, Money(recovery.PaymentThisCycle));
        Assert.Equal(0m, Money(recovery.DueThisCycle));
        Assert.Equal(166.67m, Money(recovery.PaymentNextCycle));
        Assert.True(recovery.IsActive);
    }

    /// <summary>
    /// Cached rows only record where the fund stood at a cycle boundary. A bonus paid into the fund
    /// and then dipped into within the same cycle must still create a marked obligation.
    /// </summary>
    [Fact]
    public async Task BuildAsync_CountsAPeakReachedAndSpentInsideOneCycle()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 1000m);
        var bonus = Add(context, "bonus", new DateTime(2026, 7, 2), "Stability", 3000m);
        var spend = Add(context, "spend", new DateTime(2026, 7, 20), "Stability", -1200m);
        await context.SaveChangesAsync();

        // Ends the cycle at 2,800 -- above the 1,000 it opened on, so cycle-ending rows alone see
        // no fall. The fund really did reach 4,000 and really did lose 1,200 of it.
        var recovery = await Build(context, setting, 2026, 7, opening: 1000m, current: 2800m, bonus, spend);

        Assert.Equal(1200m, Money(recovery.OutstandingShortfall));
        Assert.True(recovery.IsActive);
    }

    /// <summary>
    /// All three shapes a withdrawal takes go through one rule, because they all go through the
    /// same attribution function that produces the balance itself.
    /// </summary>
    [Theory]
    [InlineData("Stability", -400d, "Other")]
    [InlineData("Transfer:Stability->Rewards", 400d, "Transfer")]
    [InlineData("Stability", -400d, "Adjustment")]
    public async Task BuildAsync_CountsEveryShapeOfWithdrawal(string ledgerCategory, double amount, string category)
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 2000m);
        var withdrawal = Add(context, "out-1", new DateTime(2026, 7, 4), ledgerCategory, (decimal)amount, category);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2000m, current: 1600m, withdrawal);

        Assert.True(recovery.IsActive);
        Assert.Equal(400m, Money(recovery.MarkedTotal));
    }

    [Fact]
    public async Task BuildAsync_DoesNotAskForADrawdownMarkedSpentForGood()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 2000m);
        Add(
            context,
            "out-1",
            new DateTime(2026, 7, 4),
            "Stability",
            -400m,
            intent: StabilityReloadIntent.NotRequired);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2000m, current: 1600m);

        Assert.False(recovery.IsActive);
        Assert.Equal(0m, Money(recovery.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_KeepsMarkedAndRepaidTotalsAcrossCycles()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 1000m);
        Add(context, "out-1", new DateTime(2026, 6, 4), "Stability", -500m);
        var repayment = Add(
            context,
            "in-2",
            new DateTime(2026, 7, 4),
            "Transfer:Rewards->Stability",
            200m,
            "Transfer");
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 500m, current: 700m, repayment);

        Assert.Equal(500m, Money(recovery.MarkedTotal));
        Assert.Equal(200m, Money(recovery.RepaidTotal));
        Assert.Equal(300m, Money(recovery.OutstandingShortfall));
        Assert.Equal("2026-06-04", recovery.RecoveryFromDate);
    }

    /// <summary>
    /// A carried drawdown that this cycle's repayment cleared outright leaves the reported figures
    /// entirely, taking the window with it. Counting it kept the December 500 in the ask forever:
    /// the total only ever grew, one drawdown at a time, and never came back down.
    /// </summary>
    [Fact]
    public async Task BuildAsync_DropsACarriedDrawdownPutBackInFull()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 1000m);
        Add(context, "old-drawdown", new DateTime(2026, 6, 4), "Stability", -500m);
        var currentDrawdown = Add(context, "current-drawdown", new DateTime(2027, 1, 4), "Stability", -300m);
        var repayment = Add(
            context,
            "current-repayment",
            new DateTime(2027, 1, 4),
            "Stability",
            600m,
            "Reimbursement");
        // Build starts from the persisted previous-cycle queue. Seed the carried 500 explicitly so
        // this test isolates the cross-cycle reporting window from the cache-building path.
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 12,
            StabilityBalance = 500m,
            StabilityReloadOutstanding = 500m,
            StabilityReloadOldestDate = new DateOnly(2026, 6, 4)
        });
        await context.SaveChangesAsync();

        var recovery = await Build(
            context,
            setting,
            2027,
            1,
            opening: 500m,
            current: 800m,
            currentDrawdown,
            repayment);

        // The carried 500 is fully back, so only the current 300 is still asked about -- 100 of
        // which the same repayment already covered.
        Assert.Equal(300m, Money(recovery.MarkedTotal));
        Assert.Equal(100m, Money(recovery.RepaidTotal));
        Assert.Equal(200m, Money(recovery.OutstandingShortfall));
        Assert.Equal("2027-01-04", recovery.RecoveryFromDate);
        // June's share was due this cycle and the repayment covered it; January's starts next cycle.
        Assert.Equal(StabilityIouStatus.Covered, recovery.Status);
    }

    /// <summary>
    /// The client replays the current cycle itself and needs the same opening queue the server used.
    /// Sending only the aggregate leaves it unable to tell a partly-repaid carried drawdown from one
    /// already put back in full, which is the same defect one layer out.
    /// </summary>
    [Fact]
    public async Task BuildAsync_SendsTheCarriedObligationsTheClientHasToReplayFrom()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 1000m);
        Add(context, "old-drawdown", new DateTime(2026, 6, 4), "Stability", -500m);
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 12,
            StabilityBalance = 500m,
            StabilityReloadOutstanding = 300m,
            StabilityReloadOldestDate = new DateOnly(2026, 6, 4),
            StabilityReloadObligations = StabilityReloadObligationCache.Serialize(
            [
                new ReloadObligation("settled", 200m, 0m, new DateOnly(2026, 6, 1)),
                new ReloadObligation("old-drawdown", 500m, 300m, new DateOnly(2026, 6, 4))
            ])
        });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2027, 1, opening: 500m, current: 500m);

        // Only the still-owing entry travels; the settled one has nothing to carry.
        var carried = Assert.Single(recovery.OpeningObligations);
        Assert.Equal("old-drawdown", carried.TransactionId);
        Assert.Equal(500m, Money(carried.OriginalAmount));
        Assert.Equal(300m, Money(carried.RemainingAmount));
        Assert.Equal("2026-06-04", carried.Date);
        // And the reported figures agree with it: 500 asked back, 200 of it already returned.
        Assert.Equal(500m, Money(recovery.MarkedTotal));
        Assert.Equal(200m, Money(recovery.RepaidTotal));
        Assert.Equal(300m, Money(recovery.OutstandingShortfall));
    }

    /// <summary>
    /// The other half of the same rule: a carried drawdown only partly put back stays in the figures
    /// at its full original amount, with what has gone back reported against it.
    /// </summary>
    [Fact]
    public async Task BuildAsync_KeepsACarriedDrawdownOnlyPartlyPutBack()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 1000m);
        Add(context, "old-drawdown", new DateTime(2026, 6, 4), "Stability", -500m);
        var repayment = Add(
            context,
            "current-repayment",
            new DateTime(2027, 1, 4),
            "Stability",
            200m,
            "Reimbursement");
        // Carried with its identity, which is what lets the 500 be reported as a 500 partly back
        // rather than as an anonymous 300 still owed.
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 12,
            StabilityBalance = 500m,
            StabilityReloadOutstanding = 500m,
            StabilityReloadOldestDate = new DateOnly(2026, 6, 4),
            StabilityReloadObligations = StabilityReloadObligationCache.Serialize(
                [new ReloadObligation("old-drawdown", 500m, 500m, new DateOnly(2026, 6, 4))])
        });
        await context.SaveChangesAsync();

        var recovery = await Build(
            context, setting, 2027, 1, opening: 500m, current: 700m, repayment);

        Assert.Equal(500m, Money(recovery.MarkedTotal));
        Assert.Equal(200m, Money(recovery.RepaidTotal));
        Assert.Equal(300m, Money(recovery.OutstandingShortfall));
        Assert.Equal("2026-06-04", recovery.RecoveryFromDate);
        Assert.Equal("2026-06", Assert.Single(recovery.Withdrawals).OriginCycleKey);
    }

    /// <summary>
    /// The reported defect, end to end: an unfinished put-back followed by a fresh drawdown must not
    /// make the total climb. Each new drawdown used to be added to a running sum that never dropped
    /// the ones already settled.
    /// </summary>
    [Fact]
    public async Task BuildAsync_DoesNotAccumulateSettledDrawdownsAcrossCycles()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 2000m);
        // Cycle one: 500 out, 400 back. 100 of the 500 is still owed.
        Add(context, "out-1", new DateTime(2026, 6, 4), "Stability", -500m);
        Add(context, "back-1", new DateTime(2026, 6, 20), "Stability", 400m, "Reimbursement");
        // Cycle two: 300 more out, then 100 back -- which settles the first drawdown outright.
        var secondDrawdown = Add(context, "out-2", new DateTime(2026, 7, 4), "Stability", -300m);
        var secondRepayment = Add(
            context, "back-2", new DateTime(2026, 7, 20), "Stability", 100m, "Reimbursement");
        await context.SaveChangesAsync();

        var recovery = await Build(
            context, setting, 2026, 7,
            opening: 1900m, current: 1700m,
            secondDrawdown, secondRepayment);

        // Only the second drawdown still owes anything, and nothing has gone against it.
        Assert.Equal(300m, Money(recovery.MarkedTotal));
        Assert.Equal(0m, Money(recovery.RepaidTotal));
        Assert.Equal(300m, Money(recovery.OutstandingShortfall));
        Assert.Equal("2026-07-04", recovery.RecoveryFromDate);
    }

    [Fact]
    public async Task BuildAsync_IgnoresMoneyMovingIntoTheFund()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 5, 4), "Stability", 2000m);
        var topUp = Add(context, "in-2", new DateTime(2026, 7, 4), "Transfer:Rewards->Stability", 300m, "Transfer");
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 2000m, current: 2300m, topUp);

        Assert.False(recovery.IsActive);
        Assert.Empty(recovery.Withdrawals);
    }

    /// <summary>
    /// The ordering trap. InvalidateFromAsync deletes cached rows on every transaction mutation, so
    /// reading reload state before rebuilding the cache under-reports the obligation.
    /// </summary>
    [Fact]
    public async Task BuildAsync_RebuildsTheCacheBeforeReadingReloadState()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 3000m);
        Add(context, "out-1", new DateTime(2026, 6, 4), "Stability", -900m);
        await context.SaveChangesAsync();

        var cycleBalanceService = new CycleBalanceService(context);
        await cycleBalanceService.EnsureComputedThroughAsync(2026, 7, CycleDay);
        // Simulates the state right after any transaction edit: the whole cache is gone.
        await cycleBalanceService.InvalidateFromAsync(2026, 1);
        Assert.Empty(await context.CycleBalances.ToListAsync());

        var recovery = await Build(context, setting, 2026, 7, opening: 2100m, current: 2100m);

        Assert.Equal(900m, Money(recovery.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_RebuildsMalformedPositiveOpeningObligationsFromHistory()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 1000m);
        Add(context, "old-drawdown", new DateTime(2026, 6, 4), "Stability", -300m);
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 6,
            StabilityBalance = 700m,
            StabilityReloadOutstanding = 300m,
            StabilityReloadOldestDate = new DateOnly(2026, 6, 4),
            StabilityReloadObligations = null
        });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 700m, current: 700m);

        var withdrawal = Assert.Single(recovery.Withdrawals);
        Assert.Equal("2026-06", withdrawal.OriginCycleKey);
        Assert.Equal(3, withdrawal.RepaymentCycles);
        Assert.Equal(100m, Money(recovery.PaymentThisCycle));
        var rebuiltJune = await context.CycleBalances.SingleAsync(
            balance => balance.Year == 2026 && balance.MonthIndex == 6);
        Assert.False(string.IsNullOrWhiteSpace(rebuiltJune.StabilityReloadObligations));
    }

    [Fact]
    public async Task BuildAsync_CarriesSelectedTermAcrossCycleBoundaries()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "opening", new DateTime(2026, 6, 3), "Stability", 1000m);
        var drawdown = Add(context, "drawdown", new DateTime(2026, 6, 4), "Stability", -240m,
            intent: StabilityReloadIntent.Required);
        drawdown.StabilityRepaymentCycles = 24;
        await context.SaveChangesAsync();
        await new CycleBalanceService(context).EnsureComputedThroughAsync(2026, 7, CycleDay);

        var recovery = await Build(context, setting, 2026, 7, opening: 760m, current: 760m);

        Assert.Equal(24, Assert.Single(recovery.OpeningObligations).RepaymentCycles);
        Assert.Equal(24, Assert.Single(recovery.Withdrawals).RepaymentCycles);
        Assert.Equal(10m, Money(recovery.PaymentThisCycle));
        Assert.Equal(24, recovery.EstimatedCyclesLeft);
    }

    [Fact]
    public async Task BuildAsync_ReportsWhatSavingsGoalsStillNeedThisCycle()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service",
            TargetAmount = 600m,
            EarmarkedAmount = 0m,
            TargetDate = new DateTime(2026, 7, 20),
            Status = SavingsGoalStatus.Active,
            Priority = "Medium"
        });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 0m, current: 0m);

        // Due inside the current cycle, so the whole 600 is owed now and the draw must stay above it.
        Assert.Equal(600m, Money(recovery.RewardsCommitted));
    }

    [Fact]
    public async Task BuildAsync_PutsCommitmentPaceIntoTheRewardsFloorOnly()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        context.SavingsGoals.AddRange(
            // A finished Essentials commitment is history; it holds no money and owes nothing.
            new SavingsGoal
            {
                Name = "Old essentials reserve",
                TargetAmount = 600m,
                EarmarkedAmount = 0m,
                TargetDate = new DateTime(2026, 7, 20),
                Status = SavingsGoalStatus.Completed,
                Priority = "Medium",
                FundingBucket = SavingsGoalFundingBucket.Essentials
            },
            new SavingsGoal
            {
                Name = "Rewards reserve",
                TargetAmount = 400m,
                EarmarkedAmount = 0m,
                TargetDate = new DateTime(2026, 7, 20),
                Status = SavingsGoalStatus.Active,
                Priority = "Medium",
                FundingBucket = SavingsGoalFundingBucket.Rewards
            });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 0m, current: 0m);

        Assert.Equal(0m, Money(recovery.EssentialsCommitted));
        Assert.Equal(400m, Money(recovery.RewardsCommitted));
    }

    // Commitments may now draw on any bucket. A top-up taken from Essentials or Growth must leave
    // what those commitments hold and still need this cycle, exactly as Rewards already did.
    [Fact]
    public async Task BuildAsync_AddsEachOpenCommitmentToTheFloorOfItsOwnBucket()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        context.SavingsGoals.AddRange(
            OpenGoal("Car service", 300m, 300m, SavingsGoalFundingBucket.Essentials),
            OpenGoal("Brokerage top-up", 250m, 250m, SavingsGoalFundingBucket.Growth),
            OpenGoal("Concert", 100m, 100m, SavingsGoalFundingBucket.Rewards),
            OpenGoal("Buffer pocket", 80m, 80m, SavingsGoalFundingBucket.Stability));
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 0m, current: 0m);

        Assert.Equal(300m, Money(recovery.EssentialsCommitted));
        Assert.Equal(250m, Money(recovery.GrowthCommitted));
        Assert.Equal(100m, Money(recovery.RewardsCommitted));
    }

    // Fully earmarked, so the floor is the earmark alone and does not depend on pacing.
    private static SavingsGoal OpenGoal(string name, decimal target, decimal earmarked, string bucket) => new()
    {
        Name = name,
        TargetAmount = target,
        EarmarkedAmount = earmarked,
        TargetDate = new DateTime(2026, 7, 20),
        Status = SavingsGoalStatus.Active,
        Priority = "Medium",
        FundingBucket = bucket,
    };

    /// <summary>
    /// A goal's pace is measured from today's deadline distance and its tally is keyed to the live
    /// cycle, so asking it about a closed cycle reports a commitment that cannot still be owed.
    /// Only the current cycle can carry a top-up offer, so the figure has no reader there anyway.
    /// </summary>
    [Fact]
    public async Task BuildAsync_LeavesGoalCommitmentsOutOfACycleThatHasAlreadyClosed()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        context.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Car service",
            TargetAmount = 600m,
            EarmarkedAmount = 0m,
            TargetDate = new DateTime(2026, 7, 20),
            Status = SavingsGoalStatus.Active,
            Priority = "Medium"
        });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 5, opening: 0m, current: 0m);

        Assert.Equal(0m, Money(recovery.RewardsCommitted));
    }

    [Fact]
    public async Task BuildAsync_IncludesPendingRewardsBillsInTheRecoveryFloor()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        await context.SaveChangesAsync();

        var recovery = await BuildWithRewards(
            context,
            setting,
            2026,
            7,
            opening: 0m,
            current: 0m,
            rewardsRecurringCommitted: 150m);

        Assert.Equal(150m, Money(recovery.RewardsCommitted));
    }

    [Fact]
    public async Task BuildAsync_IncludesPendingGrowthBillsInTheRecoveryFloor()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        context.SavingsGoals.Add(OpenGoal("Brokerage top-up", 250m, 250m, SavingsGoalFundingBucket.Growth));
        await context.SaveChangesAsync();

        var recovery = await NewService(context).BuildAsync(
            setting, 2026, 7, [], 0m, 0m, essentialsCommitted: 0m, growthRecurringCommitted: 900m);

        Assert.Equal(1150m, Money(recovery.GrowthCommitted));
        Assert.Equal(0m, Money(recovery.RewardsCommitted));
    }

    [Fact]
    public async Task BuildAsync_SplitsAProposedTopUpAcrossTheThreeContributingBuckets()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 0m, current: 0m);

        Assert.Equal(new[] { "Essentials", "Growth", "Rewards" }, recovery.SuggestedDraws.Select(draw => draw.Bucket));
        Assert.Equal(1m, recovery.SuggestedDraws.Sum(draw => draw.Share));
    }

    [Fact]
    public async Task GetStabilityStateAsync_ReadsTheLiveBalance()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 7, 4), "Stability", 250m);
        await context.SaveChangesAsync();

        var state = await NewService(context).GetStabilityStateAsync(setting);

        Assert.Equal(250m, state.CurrentBalance);
        Assert.Equal(10000m, state.Target);
    }

    /// <summary>
    /// Re-saving a salary must be measured against the fund WITHOUT its own earlier contribution.
    /// Counting it would make an edit look like it had already filled the headroom it is asking for.
    /// </summary>
    [Fact]
    public async Task GetStabilityStateAsync_ExcludesTheTransactionBeingSavedAndItsSplitChildren()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "salary", new DateTime(2026, 7, 4), "IncomeSplit:50,25,15,10", 1000m);
        Add(context, "salary-split-Stability", new DateTime(2026, 7, 4), "Transfer:Income->Stability", 150m, "Transfer");
        Add(context, "other", new DateTime(2026, 7, 5), "Stability", 40m);
        await context.SaveChangesAsync();

        var state = await NewService(context).GetStabilityStateAsync(setting, "salary");

        // Only the unrelated 40 survives: both the parent's own 15% share and the child row it
        // generated are excluded, and neither is double counted.
        Assert.Equal(40m, state.CurrentBalance);
    }

    /// <summary>
    /// Moving a salary into a later cycle: its old share is inside that cycle's opening balance, so
    /// excluding it only from the cycle's own rows would let it eat its own target headroom.
    /// </summary>
    [Fact]
    public async Task GetStabilityStateAsync_ExcludesASalaryBeingMovedOutOfAnEarlierCycle()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 1000m);
        Add(context, "base", new DateTime(2026, 5, 4), "Stability", 950m);
        Add(context, "salary", new DateTime(2026, 6, 4), "Income", 1000m);
        Add(context, "salary-split-Stability", new DateTime(2026, 6, 4), "Transfer:Income->Stability", 100m, "Transfer");
        await context.SaveChangesAsync();

        var state = await NewService(context).GetStabilityStateAsync(
            setting, new DateOnly(2026, 7, 2), "salary");

        Assert.Equal(950m, state.CurrentBalance);
    }

    // What the salary repaid in its old cycle is owed again without it, a withdrawal it settled
    // included, and a put-back made since then moves on to what is owed instead.
    [Fact]
    public async Task GetStabilityStateAsync_OwesAgainWhatASalaryMovedOutOfAnEarlierCycleRepaid()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "base", new DateTime(2026, 4, 4), "Stability", 5000m);
        Add(context, "vet", new DateTime(2026, 5, 4), "Stability", -200m).StabilityRepaymentCycles = 1;
        Add(context, "roof", new DateTime(2026, 5, 5), "Stability", -1000m).StabilityRepaymentCycles = 10;
        Add(context, "salary", new DateTime(2026, 6, 4), "Income", 2000m);
        Add(context, "salary-split-Stability", new DateTime(2026, 6, 4), "Transfer:Income->Stability", 300m, "Transfer");
        Add(context, "back", new DateTime(2026, 7, 4), "Transfer:Growth->Stability", 150m, "Transfer");
        await context.SaveChangesAsync();
        var service = NewService(context);

        var recorded = await service.GetStabilityStateAsync(setting, new DateOnly(2026, 8, 2));
        var without = await service.GetStabilityStateAsync(setting, new DateOnly(2026, 8, 2), "salary");

        Assert.Equal((4250m, 750m), (recorded.CurrentBalance, recorded.OutstandingObligation));
        Assert.Equal((3950m, 1050m), (without.CurrentBalance, without.OutstandingObligation));
        Assert.Equal(["vet", "roof"], without.Position.Opening.Obligations!.Select(item => item.TransactionId));
        Assert.Equal([50m, 1000m], without.Position.Opening.Obligations!.Select(item => item.RemainingAmount));
    }

    [Fact]
    public async Task BuildAsync_SendsTheCyclesTargetTimelineForTheClientReplay()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 2000m);
        context.StabilityPlanRevisions.AddRange(
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                TargetStabilityFund = 1000m,
                StabilityAlloc = 0.15m,
            },
            new StabilityPlanRevision
            {
                EffectiveAt = new DateTime(2026, 7, 4, 9, 30, 0, DateTimeKind.Utc),
                TargetStabilityFund = 2000m,
                StabilityAlloc = 0.15m,
            });
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 0m, current: 0m);

        Assert.Collection(recovery.PlanPoints,
            point =>
            {
                Assert.Equal("1970-01-01T00:00:00.000Z", point.EffectiveAt);
                Assert.Equal(1000m, ObfuscationHelper.Deobfuscate(point.Target));
            },
            point =>
            {
                Assert.Equal("2026-07-04T09:30:00.000Z", point.EffectiveAt);
                Assert.Equal(2000m, ObfuscationHelper.Deobfuscate(point.Target));
            });
    }

    [Fact]
    public async Task BuildAsync_CarriedDrawdownAcrossMultipleCycles_RetainsRecoveryFromDateAndMarkedTotalThroughCache()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 5000m);
        Add(context, "drawdown-1", new DateTime(2026, 5, 10), "Stability", -500m);
        await context.SaveChangesAsync();

        // Advance 3 cycles without repaying. Cache rebuilds across multiple cycles.
        var recovery = await Build(context, setting, 2026, 8, opening: 4500m, current: 4500m);

        Assert.True(recovery.IsActive);
        Assert.Equal(500m, Money(recovery.OutstandingShortfall));
        Assert.Equal(500m, Money(recovery.MarkedTotal));
        Assert.Equal(0m, Money(recovery.RepaidTotal));
        Assert.Equal("2026-05-10", recovery.RecoveryFromDate);
    }

    [Fact]
    public async Task BuildAsync_NegativeBalanceCorrectionContributesNothingToMarkedOrRepaidTotals()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "in-1", new DateTime(2026, 6, 4), "Stability", 5000m);
        var correction = Add(
            context,
            "corr-1",
            new DateTime(2026, 7, 4),
            "Stability",
            -200m,
            category: "Adjustment",
            isAccountBalanceAdjustment: true);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 5000m, current: 4800m, correction);

        Assert.False(recovery.IsActive);
        Assert.Equal(0m, Money(recovery.MarkedTotal));
        Assert.Equal(0m, Money(recovery.RepaidTotal));
        Assert.Equal(0m, Money(recovery.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_CycleClearedByAttainmentDoesNotRestartRecoveryWindow()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 5000m);
        Add(context, "in-1", new DateTime(2026, 4, 4), "Stability", 5000m);
        // Cycle 2026-05: drawdown -500, then +500 reaches 5000 target and clears queue
        Add(context, "drawdown-1", new DateTime(2026, 5, 2), "Stability", -500m);
        Add(context, "deposit-1", new DateTime(2026, 5, 10), "Stability", 500m);
        // Cycle 2026-06: no drawdowns
        await context.SaveChangesAsync();

        var cycleBalanceService = new CycleBalanceService(context);
        await cycleBalanceService.EnsureComputedThroughAsync(2026, 7, CycleDay);

        var recovery = await Build(context, setting, 2026, 7, opening: 5000m, current: 5000m);

        Assert.False(recovery.IsActive);
        Assert.Equal(StabilityIouStatus.Clear, recovery.Status);
    }

    [Fact]
    public async Task BuildAsync_OrdinarySalarySharePutsTheWithdrawalBack()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 1000m);
        Add(context, "opening", new DateTime(2026, 5, 4), "Stability", 1000m);
        Add(context, "prior-drawdown", new DateTime(2026, 6, 4), "Stability", -300m);

        var salary = Add(context, "salary", new DateTime(2026, 7, 4), "Income", 2000m);
        salary.StabilityRecoveryTopUpAmount = 0m;
        var stabilityShare = Add(
            context,
            "salary-split-Stability",
            new DateTime(2026, 7, 4),
            "Transfer:Income->Stability",
            300m,
            category: "Transfer");
        await context.SaveChangesAsync();

        var recovery = await Build(
            context,
            setting,
            2026,
            7,
            opening: 700m,
            current: 1000m,
            salary,
            stabilityShare);

        Assert.False(recovery.IsActive);
        Assert.Equal(0m, Money(recovery.OutstandingShortfall));
        Assert.Equal(0m, Money(recovery.MarkedTotal));
        Assert.Equal(0m, Money(recovery.RepaidTotal));
        Assert.Null(recovery.RecoveryFromDate);
        // The salary share itself put the 300 back, so nothing was left for the target to clear.
        Assert.Equal(0m, Money(recovery.ClearedAtTargetThisCycle));
        Assert.Equal(StabilityIouStatus.Clear, recovery.Status);
    }

    [Fact]
    public async Task ReachingTheTargetReportsTheSameClearedAmountOnTheDashboardAndTheSchedule()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 1000m);
        Add(context, "opening", new DateTime(2026, 5, 4), "Stability", 1200m);
        Add(context, "drawdown", new DateTime(2026, 6, 4), "Stability", -500m);
        var deposit = Add(context, "deposit", new DateTime(2026, 7, 4), "Stability", 300m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 700m, current: 1000m, deposit);
        // Ask AI reads the schedule rather than the dashboard block, so it has to say the same.
        var schedule = await NewService(context)
            .GetRecoveryScheduleAsync(setting, new DateOnly(2026, 7, 10));

        Assert.Equal(200m, Money(recovery.ClearedAtTargetThisCycle));
        Assert.Equal(200m, schedule.ClearedAtTargetThisCycle);
        Assert.Equal(0m, Money(recovery.OutstandingShortfall));
        Assert.Equal(0m, schedule.Outstanding);
    }

    // The fund is 500 short while 1200 is owed: the third payment fills it, which clears the rest.
    [Fact]
    public async Task ThePlanEndsWithThePaymentThatFillsTheFund()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 1000m);
        Add(context, "opening", new DateTime(2026, 5, 4), "Stability", 1000m);
        // The fund was over its target before, so less is missing than was taken out.
        var surplus = Add(context, "surplus", new DateTime(2026, 7, 2), "Stability", 700m);
        var withdrawal = Add(context, "withdrawal", new DateTime(2026, 7, 4), "Stability", -1200m);
        withdrawal.StabilityRepaymentCycles = 6;
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 1000m, current: 500m, surplus, withdrawal);
        var schedule = await NewService(context)
            .GetRecoveryScheduleAsync(setting, new DateOnly(2026, 7, 10));

        Assert.Equal(1200m, Money(recovery.OutstandingShortfall));
        Assert.Equal(200m, Money(recovery.PaymentNextCycle));
        Assert.Equal(3, recovery.EstimatedCyclesLeft);
        Assert.Equal("2026-10", recovery.EstimatedClearCycleKey);
        Assert.Equal([200m, 200m, 100m], schedule.Plan.Schedule.Select(cycle => cycle.Payment));
        Assert.Equal(0m, schedule.Plan.Schedule[^1].OwedAfter);
    }

    // Taken out in June, corrected in July and again in August: what the first correction put back
    // has to survive the cycle boundary for the second one to take it away.
    [Fact]
    public async Task ACorrectionIsTakenBackByALaterOneInAnotherCycle()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 10000m);
        Add(context, "opening", new DateTime(2026, 5, 4), "Stability", 5000m);
        Add(context, "withdrawal", new DateTime(2026, 6, 4), "Stability", -1200m).StabilityRepaymentCycles = 12;
        Add(context, "up", new DateTime(2026, 7, 5), "Stability", 700m).IsAccountBalanceAdjustment = true;
        Add(context, "down", new DateTime(2026, 8, 5), "Stability", -900m).IsAccountBalanceAdjustment = true;
        Add(context, "up-again", new DateTime(2026, 9, 5), "Stability", 250m).IsAccountBalanceAdjustment = true;
        await context.SaveChangesAsync();

        async Task<decimal> Owed(int month) => (await NewService(context)
            .GetStabilityStateAsync(setting, new DateOnly(2026, month, 20))).OutstandingObligation;

        Assert.Equal(1200m, await Owed(6));
        Assert.Equal(500m, await Owed(7));
        Assert.Equal(1200m, await Owed(8));
        // 200 of it only makes up for what August took beyond July's 700.
        Assert.Equal(1150m, await Owed(9));

        var dashboard = await Build(context, setting, 2026, 8, opening: 4500m, current: 3600m,
            context.Transactions.Local.Single(transaction => transaction.Id == "down"));
        Assert.Equal(700m, Money(dashboard.OpeningCorrections));
        Assert.Equal(1200m, Money(dashboard.OutstandingShortfall));
    }

    [Fact]
    public async Task BuildAsync_CycleWithNothingOwedReportsNothingClearedAtTarget()
    {
        await using var context = NewContext();
        var setting = SeedSetting(context, target: 1000m);
        Add(context, "opening", new DateTime(2026, 5, 4), "Stability", 1000m);
        var deposit = Add(context, "deposit", new DateTime(2026, 7, 4), "Stability", 100m);
        await context.SaveChangesAsync();

        var recovery = await Build(context, setting, 2026, 7, opening: 1000m, current: 1100m, deposit);

        Assert.Equal(0m, Money(recovery.ClearedAtTargetThisCycle));
    }

    private static async Task<StabilityRecoveryDto> Build(
        AppDbContext context,
        FinancialSetting setting,
        int year,
        int monthIndex,
        decimal opening,
        decimal current,
        params Transaction[] activeCycleTxs)
    {
        return await BuildWithRewards(context, setting, year, monthIndex, opening, current, 0m, activeCycleTxs);
    }

    private static async Task<StabilityRecoveryDto> BuildWithRewards(
        AppDbContext context,
        FinancialSetting setting,
        int year,
        int monthIndex,
        decimal opening,
        decimal current,
        decimal rewardsRecurringCommitted,
        params Transaction[] activeCycleTxs)
    {
        return await NewService(context).BuildAsync(
            setting,
            year,
            monthIndex,
            activeCycleTxs,
            opening,
            current,
            essentialsCommitted: 0m,
            rewardsRecurringCommitted: rewardsRecurringCommitted);
    }

    private static StabilityRecoveryService NewService(AppDbContext context)
    {
        return new StabilityRecoveryService(
            context,
            new CycleBalanceService(context),
            new FinancialClock(
                TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
                new FixedTimeProvider(new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero))));
    }

    private static AppDbContext NewContext() => TestHelpers.NewInMemoryContext();

    private static FinancialSetting SeedSetting(AppDbContext context, decimal target)
    {
        var setting = new FinancialSetting
        {
            EssentialsAlloc = 0.50m,
            GrowthAlloc = 0.25m,
            StabilityAlloc = 0.15m,
            RewardsAlloc = 0.10m,
            TargetStabilityFund = target,
            StabilityOverflowRedirect = StabilityOverflowRedirectOptions.GrowthRewards,
            CycleDay = CycleDay
        };
        context.FinancialSettings.Add(setting);
        return setting;
    }

    private static Transaction Add(
        AppDbContext context,
        string id,
        DateTime date,
        string ledgerCategory,
        decimal amount,
        string category = "Other",
        string intent = StabilityReloadIntent.Unanswered,
        bool isAccountBalanceAdjustment = false)
    {
        var transaction = new Transaction
        {
            Id = id,
            Date = DateTime.SpecifyKind(date, DateTimeKind.Utc),
            Description = id,
            Category = category,
            LedgerCategory = ledgerCategory,
            Amount = amount,
            StabilityReloadIntent = intent,
            IsAccountBalanceAdjustment = isAccountBalanceAdjustment
        };
        context.Transactions.Add(transaction);
        return transaction;
    }

    private static decimal Money(string obfuscated) => ObfuscationHelper.Deobfuscate(obfuscated);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
