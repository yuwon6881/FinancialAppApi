using FinancialAppApi.Services.Forecast;

namespace FinancialAppApi.Tests.Forecast;

public sealed class CashFlowForecastCalculatorTests
{
    private static readonly ForecastPeriod Current = new(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 27), "Rest of this cycle", true);
    private static readonly ForecastPeriod December = new(new DateOnly(2026, 11, 28), new DateOnly(2026, 12, 27), "Dec", false);
    private static readonly ForecastPeriod January = new(new DateOnly(2026, 12, 28), new DateOnly(2027, 1, 27), "Jan", false);

    private static CashFlowForecastInput Input(
        decimal? income = 4800m,
        decimal stabilityOpening = 0m,
        decimal stabilityTarget = 0m,
        decimal? everyday = null,
        decimal essentialsOpening = 0m,
        params ForecastItem[] items) => new(
        [Current, December, January],
        new Dictionary<string, decimal>
        {
            ["Essentials"] = essentialsOpening,
            ["Stability"] = stabilityOpening,
        },
        new ForecastAllocations(0.50m, 0.25m, 0.15m, 0.10m),
        stabilityTarget,
        "Growth 100%",
        income,
        everyday,
        items);

    [Fact]
    public void FutureCycles_ReceiveIncomeSplitByAllocation_ButTheCurrentCycleDoesNot()
    {
        var result = CashFlowForecastCalculator.Project(Input());

        Assert.Empty(result.Cycles[0].Lines);
        var december = result.Cycles[1];
        Assert.Equal(2400m, december.MoneyIn["Essentials"]);
        Assert.Equal(1200m, december.MoneyIn["Growth"]);
        Assert.Equal(720m, december.MoneyIn["Stability"]);
        Assert.Equal(480m, december.MoneyIn["Rewards"]);
        Assert.Equal(4800m, result.Cycles[2].Closing["Essentials"]);
        Assert.True(result.IncomeKnown);
    }

    [Fact]
    public void UnknownIncome_AddsNoIncomeAndIsReportedAsUnknown()
    {
        var result = CashFlowForecastCalculator.Project(Input(income: null));

        Assert.False(result.IncomeKnown);
        Assert.All(result.Cycles, cycle => Assert.Empty(cycle.Lines));
    }

    [Fact]
    public void ExplicitZero_IsKnownWithoutAddingAnyMovements()
    {
        var result = CashFlowForecastCalculator.Project(Input(income: 0m, everyday: 0m));

        Assert.True(result.IncomeKnown);
        Assert.True(result.EverydaySpendingIncluded);
        Assert.All(result.Cycles, cycle => Assert.Empty(cycle.Lines));
    }

    [Fact]
    public void StabilityReachingItsTarget_RedirectsTheSurplus_AndRecordsWhen()
    {
        // 9,500 + 720 would pass the 10,000 target, so only 500 goes to Stability in December
        // and the other 220 follows the "Growth 100%" redirect. January's share all goes to Growth.
        var result = CashFlowForecastCalculator.Project(Input(stabilityOpening: 9500m, stabilityTarget: 10000m));

        var december = result.Cycles[1];
        Assert.Equal(500m, december.MoneyIn["Stability"]);
        Assert.Equal(1420m, december.MoneyIn["Growth"]);
        Assert.True(december.StabilityTargetReached);
        Assert.Equal(December.Start, result.StabilityTargetReachedOn);

        var january = result.Cycles[2];
        Assert.Equal(0m, january.MoneyIn["Stability"]);
        Assert.Equal(1920m, january.MoneyIn["Growth"]);
    }

    [Fact]
    public void ATargetAlreadyMet_IsNotReportedAsANewMilestone()
    {
        var result = CashFlowForecastCalculator.Project(Input(stabilityOpening: 12000m, stabilityTarget: 10000m));

        Assert.Null(result.StabilityTargetReachedOn);
        Assert.All(result.Cycles, cycle => Assert.True(cycle.StabilityTargetReached));
    }

    [Fact]
    public void BillsThatPushABucketBelowZero_AreFlaggedAsShort()
    {
        var crown = new ForecastItem(new DateOnly(2026, 11, 25), -1800m, "Essentials", "Tooth crown", ForecastItemKinds.Scenario);

        var result = CashFlowForecastCalculator.Project(Input(essentialsOpening: 1000m, items: crown));

        Assert.Equal(-800m, result.Cycles[0].Closing["Essentials"]);
        Assert.Equal(["Essentials"], result.Cycles[0].ShortBuckets);
        Assert.Empty(result.Cycles[1].ShortBuckets);
    }

    [Fact]
    public void ExtraIncome_IsSplitLikeASalary_OnItsOwnDate()
    {
        var rebate = new ForecastItem(new DateOnly(2027, 1, 5), 915m, null, "Trade-in rebate", ForecastItemKinds.Scenario);

        var result = CashFlowForecastCalculator.Project(Input(income: null, items: rebate));

        var lines = result.Cycles[2].Lines;
        Assert.All(lines, line => Assert.Equal("Trade-in rebate", line.Label));
        Assert.Equal(915m, lines.Sum(line => line.Amount));
        Assert.Equal(457.50m, result.Cycles[2].MoneyIn["Essentials"]);
    }

    [Fact]
    public void IncomeSplitLines_ShareOneGroup_AndOtherLinesHaveNone()
    {
        var date = new DateOnly(2027, 1, 5);
        // Two moves under one name on one day: their halves must never read as one split income.
        ForecastItem[] items =
        [
            new(date, -100m, "Rewards", "Move", ForecastItemKinds.Scenario),
            new(date, 100m, "Essentials", "Move", ForecastItemKinds.Scenario),
            new(date, -50m, "Rewards", "Move", ForecastItemKinds.Scenario),
            new(date, 50m, "Essentials", "Move", ForecastItemKinds.Scenario),
            new(date, 915m, null, "Rebate", ForecastItemKinds.Scenario),
        ];

        var result = CashFlowForecastCalculator.Project(Input(items: items));

        var salary = result.Cycles[1].Lines.Where(line => line.Label == "Income").ToList();
        Assert.True(salary.Count > 1);
        Assert.Single(salary.Select(line => line.IncomeGroup).Distinct());
        Assert.NotNull(salary[0].IncomeGroup);

        var january = result.Cycles[2].Lines;
        Assert.All(january.Where(line => line.Label == "Move"), line => Assert.Null(line.IncomeGroup));
        var rebate = january.Where(line => line.Label == "Rebate").ToList();
        Assert.Single(rebate.Select(line => line.IncomeGroup).Distinct());
        Assert.NotNull(rebate[0].IncomeGroup);
        Assert.NotEqual(salary[0].IncomeGroup, rebate[0].IncomeGroup);
    }

    [Fact]
    public void EverydaySpending_ComesOutOfEssentials_InFutureCyclesOnly()
    {
        var result = CashFlowForecastCalculator.Project(Input(everyday: 600m));

        Assert.Equal(0m, result.Cycles[0].MoneyOut["Essentials"]);
        Assert.Equal(600m, result.Cycles[1].MoneyOut["Essentials"]);
        Assert.Equal(1800m, result.Cycles[1].Closing["Essentials"]);
        Assert.True(result.EverydaySpendingIncluded);
    }

    [Fact]
    public void IncomeSplit_KeepsEveryCent()
    {
        var result = CashFlowForecastCalculator.Project(Input(income: 1000.01m));

        Assert.Equal(1000.01m, result.Cycles[1].MoneyIn.Values.Sum());
    }

    [Fact]
    public void TwoCentsOfIncome_NeverCreatesAnOutflow_AndUsesLedgerTieOrder()
    {
        var result = CashFlowForecastCalculator.Project(Input(income: 0.02m) with
        {
            Allocations = new ForecastAllocations(0.25m, 0.25m, 0.25m, 0.25m),
        });

        var cycle = result.Cycles[1];
        Assert.Equal(0.02m, cycle.MoneyIn.Values.Sum());
        Assert.Equal(0m, cycle.MoneyOut.Values.Sum());
        Assert.Equal(["Essentials", "Growth"], cycle.Lines.Select(line => line.Bucket));
    }

    [Fact]
    public void LaterDeposit_DoesNotHideAnEarlierShortfall()
    {
        var bill = new ForecastItem(Current.Start, -150m, "Essentials", "Bill", ForecastItemKinds.Bill);
        var deposit = new ForecastItem(Current.Start.AddDays(1), 100m, "Essentials", "Deposit", ForecastItemKinds.Scenario);

        var cycle = CashFlowForecastCalculator.Project(Input(essentialsOpening: 100m, items: [bill, deposit])).Cycles[0];

        Assert.Equal(50m, cycle.Closing["Essentials"]);
        Assert.Equal(["Essentials"], cycle.ShortBuckets);
    }

    [Fact]
    public void SameDayMovements_NetTogetherForShortfallDetection()
    {
        var bill = new ForecastItem(Current.Start, -150m, "Essentials", "Bill", ForecastItemKinds.Bill);
        var deposit = new ForecastItem(Current.Start, 100m, "Essentials", "Deposit", ForecastItemKinds.Scenario);

        var cycle = CashFlowForecastCalculator.Project(Input(essentialsOpening: 100m, items: [bill, deposit])).Cycles[0];

        Assert.Equal(50m, cycle.Closing["Essentials"]);
        Assert.Empty(cycle.ShortBuckets);
    }

    [Fact]
    public void SubCentScenarioMovements_ReconcileWithTheDisplayedCycleBalances()
    {
        var deposit = new ForecastItem(Current.Start, 0.005m, "Essentials", "Deposit", ForecastItemKinds.Scenario);
        var spending = new ForecastItem(Current.Start, -0.005m, "Growth", "Spending", ForecastItemKinds.Scenario);
        var cycles = CashFlowForecastCalculator.Project(Input(income: 1m, everyday: 0.005m, items: [deposit, spending])).Cycles;

        Assert.Equal(0.01m, cycles[0].MoneyIn["Essentials"]);
        Assert.Equal(0.01m, cycles[0].MoneyOut["Growth"]);
        Assert.Equal(0.01m, cycles[1].MoneyOut["Essentials"]);
        Assert.All(cycles, cycle => Assert.All(ForecastBuckets.All, bucket =>
            Assert.Equal(cycle.Opening[bucket] + cycle.MoneyIn[bucket] - cycle.MoneyOut[bucket], cycle.Closing[bucket])));
    }

    [Fact]
    public void ABucketStillBelowZeroAtTheEndOfACycle_StaysFlagged()
    {
        // The crown leaves Essentials at -800. December's 200 is not enough to clear it, so December
        // also ends below zero even though nothing new went wrong in it.
        var crown = new ForecastItem(new DateOnly(2026, 11, 25), -1800m, "Essentials", "Tooth crown", ForecastItemKinds.Scenario);

        var result = CashFlowForecastCalculator.Project(Input(income: 400m, essentialsOpening: 1000m, items: crown));

        Assert.Equal(-600m, result.Cycles[1].Closing["Essentials"]);
        Assert.Equal(["Essentials"], result.Cycles[1].ShortBuckets);
        Assert.Equal(["Essentials"], result.Cycles[2].ShortBuckets);
    }

    [Fact]
    public void Commitments_HoldWhatTheyAreDueEachCycle_UntilTheyAreFunded()
    {
        // 120 held, 80 more due this cycle, 300 left over two later cycles: 150 each.
        var input = Input(income: null, essentialsOpening: 1000m) with
        {
            Commitments =
            [
                new ForecastCommitment("Essentials", Held: 120m, DueThisCycle: 80m, Remaining: 380m, CyclesRemaining: 3),
                new ForecastCommitment("Rewards", Held: 50m, DueThisCycle: 0m, Remaining: 0m, CyclesRemaining: 4),
            ],
        };

        var cycles = CashFlowForecastCalculator.Project(input).Cycles;

        Assert.Equal([200m, 350m, 500m], cycles.Select(cycle => cycle.Committed["Essentials"]));
        Assert.Equal([50m, 50m, 50m], cycles.Select(cycle => cycle.Committed["Rewards"]));
        Assert.Equal([0m, 0m, 0m], cycles.Select(cycle => cycle.Committed["Growth"]));
        // Setting money aside never moves it: the balance is the same with or without commitments.
        Assert.All(cycles, cycle => Assert.Equal(1000m, cycle.Closing["Essentials"]));
    }

    [Fact]
    public void AnOverdueCommitment_IsHeldInFullFromThisCycle()
    {
        var input = Input(income: null) with
        {
            Commitments = [new ForecastCommitment("Growth", Held: 10m, DueThisCycle: 90m, Remaining: 90m, CyclesRemaining: -1)],
        };

        var cycles = CashFlowForecastCalculator.Project(input).Cycles;

        Assert.All(cycles, cycle => Assert.Equal(100m, cycle.Committed["Growth"]));
    }

    [Fact]
    public void MoneyGoingIntoStability_PutsBackWhatIsOwed_AndSaysWhen()
    {
        // 1,000 owed; each salary puts 720 into Stability.
        var input = Input(stabilityOpening: 500m, stabilityTarget: 10000m) with { StabilityOwed = 1000m };

        var result = CashFlowForecastCalculator.Project(input);

        Assert.Equal([1000m, 280m, 0m], result.Cycles.Select(cycle => cycle.StabilityOwed));
        Assert.Equal(January.Start, result.StabilityPutBackOn);
    }

    [Fact]
    public void ReachingTheStabilityTarget_ClearsWhatIsStillOwed()
    {
        // Only 500 fits before the target, which settles the whole 2,000 the way the ledger does.
        var input = Input(stabilityOpening: 9500m, stabilityTarget: 10000m) with { StabilityOwed = 2000m };

        var result = CashFlowForecastCalculator.Project(input);

        Assert.Equal(0m, result.Cycles[1].StabilityOwed);
        Assert.Equal(December.Start, result.StabilityPutBackOn);
    }

    [Fact]
    public void NothingOwedToStability_ReportsNoPutBackDate()
    {
        var result = CashFlowForecastCalculator.Project(Input());

        Assert.All(result.Cycles, cycle => Assert.Equal(0m, cycle.StabilityOwed));
        Assert.Null(result.StabilityPutBackOn);
    }

    [Fact]
    public void TakingMoneyOutOfStability_NeverChangesWhatIsAlreadyOwed()
    {
        var spend = new ForecastItem(Current.Start, -300m, "Stability", "Repair", ForecastItemKinds.Scenario);
        var input = Input(income: null, stabilityOpening: 500m, items: spend) with { StabilityOwed = 100m };

        Assert.All(CashFlowForecastCalculator.Project(input).Cycles, cycle => Assert.Equal(100m, cycle.StabilityOwed));
    }

    private static ForecastItem RecordedShare(DateOnly date, string bucket, decimal amount) =>
        new(date, amount, bucket, "Salary", ForecastItemKinds.Recorded, Group: "recorded-pay");

    [Fact]
    public void PayAlreadyRecordedForACycle_IsPartOfItsIncome_NotOnTopOfIt()
    {
        var recorded = new[]
        {
            RecordedShare(December.Start, "Essentials", 1500m),
            RecordedShare(December.Start, "Growth", 1500m),
        };

        var partly = CashFlowForecastCalculator.Project(Input(items: recorded));
        var fully = CashFlowForecastCalculator.Project(Input(income: 2000m, items: recorded));
        var unknown = CashFlowForecastCalculator.Project(Input(income: null, items: recorded));

        // 3,000 of the 4,800 is recorded, so 1,800 is still to come.
        Assert.Equal(4800m, partly.Cycles[1].MoneyIn.Values.Sum());
        Assert.Equal(1800m, partly.Cycles[1].Lines.Where(line => line.Label == "Income").Sum(line => line.Amount));
        Assert.Equal(4800m, partly.Cycles[2].MoneyIn.Values.Sum());
        // More is recorded than the assumption: what is recorded stands.
        Assert.Equal(3000m, fully.Cycles[1].MoneyIn.Values.Sum());
        Assert.Equal(3000m, unknown.Cycles[1].MoneyIn.Values.Sum());
        Assert.All(unknown.Cycles[1].Lines, line => Assert.Equal("recorded-pay", line.IncomeGroup));
    }

    [Fact]
    public void AnEntryRecordedLaterThisCycle_DoesNotRepayStabilityTwice()
    {
        ForecastItem Into(DateOnly date, string kind) => new(date, 200m, "Stability", "Put back", kind);
        decimal OwedAfter(ForecastItem item) => CashFlowForecastCalculator.Project(
            Input(income: null, stabilityOpening: 500m, stabilityTarget: 10000m, items: item) with { StabilityOwed = 1000m })
            .Cycles[^1].StabilityOwed;

        // What is owed is read for the whole of this cycle, recorded entries included.
        Assert.Equal(1000m, OwedAfter(Into(Current.End, ForecastItemKinds.Recorded)));
        Assert.Equal(800m, OwedAfter(Into(Current.End, ForecastItemKinds.Scenario)));
        Assert.Equal(800m, OwedAfter(Into(December.Start, ForecastItemKinds.Recorded)));
    }
}
