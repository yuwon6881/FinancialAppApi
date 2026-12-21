using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests;

/// <summary>
/// Reaching the target settles every withdrawal owed before it, and resets what counts as put back
/// this cycle. A withdrawal taken after that in the same cycle must start next cycle on its own;
/// the settled ones must not keep charging their share now.
/// </summary>
public class StabilityIouAfterTargetTests
{
    private const int CycleDay = 1;

    // March: 600 marked over three cycles, carried into April with nothing back yet.
    private static ReloadState AprilOpening() => new(
        600m,
        new DateOnly(2026, 3, 10),
        0m,
        0m,
        [new ReloadObligation("w1", 600m, 600m, new DateOnly(2026, 3, 10), 3)]);

    [Theory]
    [InlineData(600, false)]
    [InlineData(600, true)]
    public void AWithdrawalAfterReachingTargetStartsNextCycleAlone(int inflow, bool isBalanceCorrection)
    {
        var movements = new[]
        {
            // A put-back (or a balance correction, which is not one) fills the fund to its target.
            new ReloadMovement(new DateOnly(2026, 4, 1), inflow, isBalanceCorrection ? 0m : inflow, Marked: false, "in"),
            new ReloadMovement(new DateOnly(2026, 4, 15), -300m, 0m, Marked: true, "w2", RepaymentCycles: 3),
        };
        var opening = AprilOpening();
        var replay = StabilityReloadLedger.Replay(opening, 9400m, 10000m, movements);

        var entries = StabilityRecoveryService.BuildIouEntries(opening, replay, CycleDay);
        var plan = StabilityIouPlanner.Compute("2026-04", replay.RepaidThisRun, entries);

        Assert.Equal(300m, plan.Owed);
        Assert.Equal(StabilityIouStatus.Deferred, plan.Status);
        Assert.True(plan.IsDeferred);
        Assert.Equal(0m, plan.PaymentThisCycle);
        Assert.Equal(0m, plan.DueThisCycle);
        Assert.Equal(100m, plan.PaymentNextCycle);
        Assert.Equal(3, plan.EstimatedCyclesLeft);
        Assert.Equal(["w2"], entries.Select(entry => entry.Id));
    }
}
