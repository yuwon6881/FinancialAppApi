using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.SavingsGoals;
using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests;

/// <summary>
/// Covers the pool-wide earmark invariant (SUM(earmarked) &lt;= Rewards balance) and the goal
/// lifecycle. These are the rules that keep a goal from laying claim to money that is not there.
/// </summary>
public class SavingsGoalServiceTests
{
    private static readonly DateOnly Today = new(2026, 7, 15);

    [Fact]
    public async Task GetPoolSummaryAsync_SplitsTheRewardsBalanceIntoEarmarkedAndFree()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        context.SavingsGoals.Add(NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20)));
        context.SavingsGoals.Add(NewGoal("House deposit", 60000m, earmarked: 2000m, targetDate: new DateOnly(2032, 7, 1)));
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(3000m, summary.Balance);
        Assert.Equal(2400m, summary.TotalEarmarked);
        // This -- not the 3000 -- is what a wishlist reward can actually be claimed against.
        Assert.Equal(600m, summary.Unassigned);
        Assert.Equal("2026-07", summary.CurrentCycleKey);
        Assert.True(summary.RequiredPerCycleTotal > 0m);
    }

    [Fact]
    public async Task GetPoolSummaryAsync_IsIndependentOfTheSavedReportingPeriod()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var setting = context.FinancialSettings.Single();
        setting.SelectedMonth = "Jan";
        setting.SelectedYear = 2025;
        await context.SaveChangesAsync();

        var historicalSelection = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        setting.SelectedMonth = "Dec";
        setting.SelectedYear = 2030;
        await context.SaveChangesAsync();
        var futureSelection = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal("2026-07", historicalSelection.CurrentCycleKey);
        Assert.Equal(historicalSelection, futureSelection);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_UsesClockCycleWhenSavedPeriodIsHistorical()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var setting = context.FinancialSettings.Single();
        setting.SelectedMonth = "Jan";
        setting.SelectedYear = 2025;
        var goal = NewGoal("Current commitment", 1200m, new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.True(result.TotalGranted > 0m);
        Assert.Equal("2026-07", context.SavingsGoals.Single().CycleFundedKey);
    }

    [Fact]
    public async Task CreateAndUpdateGoal_SupportsEssentialsAndRewardsAndRejectsEveryOtherBucket()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var service = NewService(context);

        foreach (var bucket in SavingsGoalFundingBucket.CommitmentBuckets)
        {
            var created = await service.CreateGoalAsync(
                NewGoal($"{bucket} goal", 100m, new DateOnly(2026, 9, 20), fundingBucket: bucket));
            Assert.Equal(SavingsGoalMutationStatus.Success, created.Status);
            Assert.Equal(bucket, created.Goal!.FundingBucket);
        }

        // Stability is safety money and Growth is for investing: neither holds a commitment.
        foreach (var bucket in new[] { SavingsGoalFundingBucket.Stability, SavingsGoalFundingBucket.Growth })
        {
            var refused = await service.CreateGoalAsync(
                NewGoal($"{bucket} goal", 100m, new DateOnly(2026, 9, 20), fundingBucket: bucket));
            Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, refused.Status);
            Assert.Equal(SavingsGoalFundingBucket.CommitmentBucketMessage, refused.Message);
        }
        Assert.DoesNotContain(context.SavingsGoals, goal => goal.FundingBucket is "Stability" or "Growth");

        var unknown = await service.CreateGoalAsync(
            NewGoal("Bad bucket", 100m, new DateOnly(2026, 9, 20), fundingBucket: "Vacation"));
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, unknown.Status);

        // A commitment no longer belongs to Rewards by default: a create must name its bucket.
        var unnamed = await service.CreateGoalAsync(
            NewGoal("No bucket", 100m, new DateOnly(2026, 9, 20), fundingBucket: string.Empty));
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, unnamed.Status);

        var toMove = context.SavingsGoals.First(goal => goal.FundingBucket == SavingsGoalFundingBucket.Rewards);
        var movedRequest = NewGoal(toMove.Name, toMove.TargetAmount, DateOnly.FromDateTime(toMove.TargetDate), fundingBucket: SavingsGoalFundingBucket.Essentials);
        movedRequest.Id = toMove.Id;
        var moved = await service.UpdateGoalAsync(toMove.Id, movedRequest);
        Assert.Equal(SavingsGoalMutationStatus.Success, moved.Status);
        Assert.Equal(SavingsGoalFundingBucket.Essentials, moved.Goal!.FundingBucket);
    }

    [Fact]
    public async Task UpdateGoalAsync_RejectsMovingEarmarkedCommitmentWhenTargetBucketLacksHeadroom()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var service = NewService(context);
        var created = await service.CreateGoalAsync(
            NewGoal("Trip", 500m, new DateOnly(2026, 9, 20), earmarked: 200m, fundingBucket: SavingsGoalFundingBucket.Rewards));
        Assert.Equal(SavingsGoalMutationStatus.Success, created.Status);

        // Essentials balance is 0, so moving a 200 earmarked commitment there must fail closed.
        var move = NewGoal("Trip", 500m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Essentials);
        move.Id = created.Goal!.Id;
        var result = await service.UpdateGoalAsync(move.Id, move);

        Assert.Equal(SavingsGoalMutationStatus.ExceedsAvailable, result.Status);
        Assert.Equal(SavingsGoalFundingBucket.Rewards, (await context.SavingsGoals.FindAsync(move.Id))!.FundingBucket);
    }

    // The PUT controller passes an empty bucket when the caller named none. Treating that as Rewards
    // would quietly move a Growth earmark into the Rewards pool on an ordinary rename.
    [Fact]
    public async Task UpdateGoalAsync_KeepsTheCurrentBucketWhenTheEditNamesNone()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var service = NewService(context);
        var created = await service.CreateGoalAsync(
            NewGoal("School fees", 300m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Essentials));
        Assert.Equal(SavingsGoalMutationStatus.Success, created.Status);

        var rename = NewGoal("Term fees", 300m, new DateOnly(2026, 9, 20), fundingBucket: string.Empty);
        rename.Id = created.Goal!.Id;
        var result = await service.UpdateGoalAsync(rename.Id, rename);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(SavingsGoalFundingBucket.Essentials, result.Goal!.FundingBucket);
        Assert.Equal("Term fees", result.Goal.Name);
    }

    [Fact]
    public async Task NothingMovesOrAddsMoneyIntoACommitmentInStabilityOrGrowth()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var service = NewService(context);
        var created = await service.CreateGoalAsync(
            NewGoal("Trip", 500m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Rewards));
        Assert.Equal(SavingsGoalMutationStatus.Success, created.Status);

        // An edit can't move a commitment into either bucket.
        foreach (var bucket in new[] { SavingsGoalFundingBucket.Stability, SavingsGoalFundingBucket.Growth })
        {
            var move = NewGoal("Trip", 500m, new DateOnly(2026, 9, 20), fundingBucket: bucket);
            move.Id = created.Goal!.Id;
            var moved = await service.UpdateGoalAsync(move.Id, move);
            Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, moved.Status);
        }
        Assert.Equal(SavingsGoalFundingBucket.Rewards, context.SavingsGoals.AsEnumerable().Single(goal => goal.Name == "Trip").FundingBucket);

        // Nor can a deleted one be brought back there, or a cycle's money be poured in.
        var restore = NewGoal("Old trip", 500m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Stability);
        restore.ClientKey = "restore-old-trip";
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, (await service.RestoreDeletedGoalAsync(restore)).Status);
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, (await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Growth)).Status);

        // One saved before the rule can still give its money back, but takes no more.
        var older = NewGoal("Older", 500m, new DateOnly(2026, 9, 20), earmarked: 200m, fundingBucket: SavingsGoalFundingBucket.Stability);
        context.SavingsGoals.Add(older);
        await context.SaveChangesAsync();
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, (await service.ContributeAsync(older.Id, 50m)).Status);
        Assert.Equal(SavingsGoalMutationStatus.Success, (await service.ContributeAsync(older.Id, -200m)).Status);
        Assert.Equal(0m, context.SavingsGoals.AsEnumerable().Single(goal => goal.Id == older.Id).EarmarkedAmount);

        // What each bucket holds can still be read, Stability and Growth included.
        Assert.Equal(SavingsGoalFundingBucket.Stability, (await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Stability)).FundingBucket);
    }

    [Fact]
    public async Task GetPoolSummaryAsync_HoldsPendingRewardsOccurrenceOutOfFreeBalance()
    {
        await using var context = NewContext(rewardsBalance: 1150m);
        context.SavingsGoals.Add(NewGoal(
            "Camera commitment",
            300m,
            targetDate: new DateOnly(2026, 9, 20),
            earmarked: 100m));
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "chatgpt-plus",
            Name = "ChatGPT Plus",
            Amount = 150m,
            Frequency = "Monthly",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            AccountId = "acct-rewards",
            StartDate = "2026-01-27",
            NextDueDate = "2026-07-27",
            DueDate = 27,
            // Tracked from this cycle, so no earlier month reads as an unpaid bill.
            OccurrenceTrackingStartDate = new DateOnly(2026, 7, 1),
            Active = true
        });
        // A transaction for the next occurrence must not settle this month's bill merely because
        // it was posted in the current cycle.
        context.Transactions.Add(new Transaction
        {
            Id = "chatgpt-next-month",
            Date = new DateTime(2026, 7, 5),
            Description = "ChatGPT Plus",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            Amount = -150m,
            AccountId = "acct-rewards",
            RecurringPaymentId = "chatgpt-plus",
            RecurringOccurrenceDate = new DateOnly(2026, 8, 27)
        });
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(850m, summary.Balance);
        Assert.Equal(100m, summary.TotalEarmarked);
        Assert.Equal(750m, summary.Unassigned);
    }

    // Last cycle's bill is still owed from this bucket. Reserving only the current cycle's
    // occurrence let a commitment or a reward claim take the money the arrears still need.
    [Fact]
    public async Task GetPoolSummaryAsync_HoldsPriorCycleUnpaidBillOutOfFreeBalance()
    {
        await using var context = NewContext(rewardsBalance: 2000m);
        context.SavingsGoals.Add(NewGoal("Holiday", 3000m, earmarked: 1000m, targetDate: new DateOnly(2027, 1, 20)));
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "streaming",
            Name = "Streaming bundle",
            Amount = 400m,
            Frequency = "Monthly",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            AccountId = "acct-rewards",
            StartDate = "2026-06-10",
            NextDueDate = "2026-07-10",
            DueDate = 10,
            OccurrenceTrackingStartDate = new DateOnly(2026, 6, 1),
            Active = true
        });
        context.RecurringPaymentOccurrences.Add(NewOccurrence("streaming", new DateOnly(2026, 6, 10), 400m, RecurringOccurrenceStatus.PartiallyPaid));
        context.RecurringPaymentOccurrences.Add(NewOccurrence("streaming", new DateOnly(2026, 7, 10), 400m, RecurringOccurrenceStatus.Pending));
        // Part of June's bill was paid this cycle; the other 300 is still owed.
        context.Transactions.Add(new Transaction
        {
            Id = "streaming-june-part",
            Date = new DateTime(2026, 7, 2),
            Description = "Streaming bundle",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            Amount = -100m,
            AccountId = "acct-rewards",
            RecurringPaymentId = "streaming",
            RecurringOccurrenceDate = new DateOnly(2026, 6, 10)
        });
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        // 1900 on hand, less June's 300 remainder and July's 400.
        Assert.Equal(1200m, summary.Balance);
        Assert.Equal(200m, summary.Unassigned);
    }

    private static RecurringPaymentOccurrence NewOccurrence(string paymentId, DateOnly date, decimal amount, string status) => new()
    {
        Id = $"occ-{paymentId}-{date:yyyyMMdd}",
        RecurringPaymentId = paymentId,
        OccurrenceDate = date,
        Name = paymentId,
        ScheduledAmount = amount,
        Category = "Entertainment",
        LedgerCategory = "Rewards",
        Status = status,
        UserId = TestHelpers.DefaultUserId
    };

    [Fact]
    public async Task GetPoolSummaryAsync_DoesNotHoldPausedPaymentOccurrenceOutOfFreeBalance()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "paused-reward",
            Name = "Paused reward bill",
            Amount = -250m,
            Frequency = "Monthly",
            Category = "Subscriptions",
            LedgerCategory = "Rewards",
            AccountId = "acct-rewards",
            StartDate = "2026-07-20",
            NextDueDate = "2026-07-20",
            DueDate = 20,
            Active = false
        });
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-paused-reward-20260720",
            RecurringPaymentId = "paused-reward",
            OccurrenceDate = new DateOnly(2026, 7, 20),
            Name = "Paused reward bill",
            ScheduledAmount = 250m,
            Category = "Subscriptions",
            LedgerCategory = "Rewards",
            Status = RecurringOccurrenceStatus.Pending,
            UserId = TestHelpers.DefaultUserId
        });
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(1000m, summary.Unassigned);
    }

    // The money for a legacy bill has already left the Rewards balance, so holding the same
    // amount back a second time as "still pending" would understate free Rewards by the bill
    // twice over. Untagged pre-ledger history is kept out of that sum by
    // OccurrenceTrackingStartDate -- the occurrence is never materialised, so it can never be
    // counted -- which is the guarantee the old posting-date fallback used to provide.
    [Fact]
    public async Task GetPoolSummaryAsync_DoesNotHoldBackBillsSettledBeforeTrackingStarted()
    {
        await using var context = NewContext(rewardsBalance: 1150m);
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "legacy-rewards-bill",
            Name = "Legacy Rewards bill",
            Amount = 150m,
            Frequency = "Monthly",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            AccountId = "acct-rewards",
            StartDate = "2026-01-27",
            NextDueDate = "2026-07-27",
            DueDate = 27,
            OccurrenceTrackingStartDate = new DateOnly(2026, 8, 1),
            Active = true
        });
        context.Transactions.Add(new Transaction
        {
            Id = "legacy-rewards-payment",
            Date = new DateTime(2026, 7, 5),
            Description = "Legacy Rewards bill",
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            Amount = -150m,
            AccountId = "acct-rewards",
            RecurringPaymentId = "legacy-rewards-bill"
        });
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(1000m, summary.Unassigned);
    }

    [Fact]
    public async Task GetPoolSummaryAsync_IgnoresCompletedGoals()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var done = NewGoal("Old goal", 500m, earmarked: 0m, targetDate: new DateOnly(2026, 6, 1));
        done.Status = SavingsGoalStatus.Completed;
        context.SavingsGoals.Add(done);
        await context.SaveChangesAsync();

        var summary = await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(0m, summary.TotalEarmarked);
        Assert.Equal(1000m, summary.Unassigned);
        Assert.Equal(0m, summary.RequiredPerCycleTotal);
    }

    [Fact]
    public async Task ContributeAsync_RejectsATopUpThatWouldClaimMoreThanThePoolHolds()
    {
        await using var context = NewContext(rewardsBalance: 500m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        // Only 100 of the 500 is unassigned; asking for 300 must fail rather than over-commit.
        var result = await NewService(context).ContributeAsync(goal.Id, 300m);

        Assert.Equal(SavingsGoalMutationStatus.ExceedsAvailable, result.Status);
        Assert.Equal(400m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task ContributeAsync_AllowsATopUpThatExactlyConsumesTheFreeRemainder()
    {
        await using var context = NewContext(rewardsBalance: 500m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).ContributeAsync(goal.Id, 100m);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(500m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task ContributeAsync_NeverEarmarksPastTheGoalTarget()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 1100m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).ContributeAsync(goal.Id, 900m);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        // Holding money the goal does not need would starve everything else for no reason.
        Assert.Equal(1200m, context.SavingsGoals.Single().EarmarkedAmount);
        // Undo and the success message must reverse what moved, not what was asked for.
        Assert.Equal(100m, result.AppliedAmount);
    }

    [Fact]
    public async Task ContributeAsync_ReportsAClampedReleaseAsTheAmountActuallyReleased()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).ContributeAsync(goal.Id, -900m);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(-400m, result.AppliedAmount);
    }

    [Fact]
    public async Task ContributeAsync_ReleasesMoneyBackToThePoolAndCannotGoNegative()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        Assert.Equal(SavingsGoalMutationStatus.Success, (await service.ContributeAsync(goal.Id, -150m)).Status);
        Assert.Equal(250m, context.SavingsGoals.Single().EarmarkedAmount);

        Assert.Equal(SavingsGoalMutationStatus.Success, (await service.ContributeAsync(goal.Id, -9999m)).Status);
        Assert.Equal(0m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task ContributeAsync_RejectsAZeroAmountAndACompletedGoal()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var active = NewGoal("Car service", 1200m, earmarked: 0m, targetDate: new DateOnly(2026, 9, 20));
        var done = NewGoal("Old goal", 500m, earmarked: 0m, targetDate: new DateOnly(2026, 6, 1));
        done.Status = SavingsGoalStatus.Completed;
        context.SavingsGoals.AddRange(active, done);
        await context.SaveChangesAsync();
        var service = NewService(context);

        Assert.Equal(SavingsGoalMutationStatus.ContributionInvalid, (await service.ContributeAsync(active.Id, 0m)).Status);
        Assert.Equal(SavingsGoalMutationStatus.AlreadyCompleted, (await service.ContributeAsync(done.Id, 50m)).Status);
    }

    [Fact]
    public async Task CreateGoalAsync_RejectsASeededEarmarkThatDoesNotFitInThePool()
    {
        await using var context = NewContext(rewardsBalance: 100m);

        var result = await NewService(context).CreateGoalAsync(
            NewGoal("Car service", 1200m, earmarked: 500m, targetDate: new DateOnly(2026, 9, 20)));

        Assert.Equal(SavingsGoalMutationStatus.ExceedsAvailable, result.Status);
        Assert.Empty(context.SavingsGoals);
    }

    [Fact]
    public async Task CreateGoalAsync_DedupesAReplayedOfflineCreateOnTheClientKey()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var service = NewService(context);
        var first = await service.CreateGoalAsync(NewGoal("Car service", 1200m, targetDate: new DateOnly(2026, 9, 20), clientKey: "op-1"));

        var replay = await service.CreateGoalAsync(NewGoal("Car service", 1200m, targetDate: new DateOnly(2026, 9, 20), clientKey: "op-1"));

        Assert.Equal(SavingsGoalMutationStatus.Success, replay.Status);
        Assert.Equal(first.Goal!.Id, replay.Goal!.Id);
        Assert.Single(context.SavingsGoals);
    }

    [Theory]
    [InlineData("", 1200, "2026-09-20", SavingsGoalMutationStatus.NameRequired)]
    [InlineData("Car service", 0, "2026-09-20", SavingsGoalMutationStatus.TargetInvalid)]
    [InlineData("Car service", -50, "2026-09-20", SavingsGoalMutationStatus.TargetInvalid)]
    [InlineData("Car service", 1200, null, SavingsGoalMutationStatus.TargetDateInvalid)]
    public async Task CreateGoalAsync_ValidatesTheGoalShape(
        string name,
        decimal target,
        string? targetDate,
        SavingsGoalMutationStatus expected)
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = new SavingsGoal
        {
            Name = name,
            TargetAmount = target,
            TargetDate = targetDate == null ? default : DateTime.Parse(targetDate)
        };

        var result = await NewService(context).CreateGoalAsync(goal);

        Assert.Equal(expected, result.Status);
        Assert.Empty(context.SavingsGoals);
    }

    [Fact]
    public async Task UpdateGoalAsync_ReleasesTheSurplusWhenTheTargetIsLowered()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 900m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).UpdateGoalAsync(goal.Id, new SavingsGoal
        {
            Id = goal.Id,
            Name = "Car service",
            TargetAmount = 600m,
            TargetDate = goal.TargetDate,
            Priority = "Medium"
        });

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        // The 300 above the new target goes back to being free rather than being held hostage.
        Assert.Equal(600m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task UpdateGoalAsync_TakesReleasedMoneyOffThisCyclesTally()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 900m, targetDate: new DateOnly(2026, 9, 20));
        // All 900 went in during the current cycle, so the goal currently owes nothing more.
        goal.CycleFundedKey = "2026-07";
        goal.CycleFundedAmount = 900m;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var service = NewService(context);
        await service.UpdateGoalAsync(goal.Id, new SavingsGoal
        {
            Id = goal.Id,
            Name = "Car service",
            TargetAmount = 100m,
            TargetDate = goal.TargetDate,
            Priority = "Medium"
        });

        // Releasing 800 has to come off this cycle's tally too, exactly as a manual release does.
        var stored = context.SavingsGoals.Single();
        Assert.Equal(100m, stored.EarmarkedAmount);
        Assert.Equal(100m, stored.CycleFundedAmount);
        Assert.Equal("2026-07", stored.CycleFundedKey);

        // And the tally has to be right for the *next* mutation: raising the target again must
        // reopen funding. With a stale 900 on the clock the goal reports nothing outstanding and
        // "Fund this cycle" silently skips it.
        await service.UpdateGoalAsync(goal.Id, new SavingsGoal
        {
            Id = goal.Id,
            Name = "Car service",
            TargetAmount = 2000m,
            TargetDate = goal.TargetDate,
            Priority = "Medium"
        });

        var summary = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        Assert.True(summary.OutstandingThisCycleTotal > 0m);
    }

    [Fact]
    public async Task UpdateGoalAsync_LeavesTheEarmarkAloneWhenTheTargetIsRaised()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 900m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        await NewService(context).UpdateGoalAsync(goal.Id, new SavingsGoal
        {
            Id = goal.Id,
            Name = "Car service (major)",
            TargetAmount = 2000m,
            TargetDate = goal.TargetDate,
            Priority = "High"
        });

        var stored = context.SavingsGoals.Single();
        Assert.Equal(900m, stored.EarmarkedAmount);
        Assert.Equal(2000m, stored.TargetAmount);
        Assert.Equal("High", stored.Priority);
    }

    [Fact]
    public async Task DeleteGoalAsync_ReleasesTheEarmarkBackToTheFreeRemainder()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 900m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        Assert.Equal(SavingsGoalMutationStatus.Success, (await service.DeleteGoalAsync(goal.Id)).Status);

        var summary = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        Assert.Equal(0m, summary.TotalEarmarked);
        Assert.Equal(3000m, summary.Unassigned);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_DistributesTheFreeRemainderAtEachGoalsPace()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var car = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        var house = NewGoal("House deposit", 60000m, earmarked: 2000m, targetDate: new DateOnly(2032, 7, 1));
        context.SavingsGoals.AddRange(car, house);
        await context.SaveChangesAsync();

        // 600 unassigned. Car needs 266.67, house wants the rest and is capped by what is left.
        var result = await NewService(context).FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(600m, result.TotalGranted);
        Assert.Equal(0m, result.FreeToSpend);
        Assert.Equal(666.67m, context.SavingsGoals.Single(goal => goal.Id == car.Id).EarmarkedAmount);
        Assert.Equal(2333.33m, context.SavingsGoals.Single(goal => goal.Id == house.Id).EarmarkedAmount);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_FundsOnlyTheRequestedBucketAndRejectsUnknownBucket()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        context.Transactions.Add(new Transaction
        {
            Id = "tx-essentials-seed",
            UserId = TestHelpers.DefaultUserId,
            Date = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc),
            PostedAt = DateTime.UtcNow,
            Description = "Essentials seed",
            Category = "Adjustment",
            LedgerCategory = "Essentials",
            Amount = 600m,
            AccountId = "acct-essentials",
        });
        var rewardsGoal = NewGoal("Reward", 500m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Rewards);
        var essentialsGoal = NewGoal("Annual car tax", 600m, new DateOnly(2026, 9, 20), fundingBucket: SavingsGoalFundingBucket.Essentials);
        context.SavingsGoals.AddRange(rewardsGoal, essentialsGoal);
        await context.SaveChangesAsync();

        var invalid = await NewService(context).FundCurrentCycleAsync("InvalidBucket");
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, invalid.Status);
        var unnamed = await NewService(context).FundCurrentCycleAsync(null);
        Assert.Equal(SavingsGoalMutationStatus.FundingBucketInvalid, unnamed.Status);

        var result = await NewService(context).FundCurrentCycleAsync(SavingsGoalFundingBucket.Essentials);
        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(200m, result.TotalGranted);
        Assert.Equal(400m, result.FreeToSpend);
        Assert.Equal(0m, (await context.SavingsGoals.FindAsync(rewardsGoal.Id))!.EarmarkedAmount);
        Assert.Equal(200m, (await context.SavingsGoals.FindAsync(essentialsGoal.Id))!.EarmarkedAmount);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_NeverPushesTotalEarmarksPastTheRewardsBalance()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        context.SavingsGoals.Add(NewGoal("Car service", 5000m, earmarked: 0m, targetDate: new DateOnly(2026, 8, 20)));
        context.SavingsGoals.Add(NewGoal("House deposit", 60000m, earmarked: 0m, targetDate: new DateOnly(2032, 7, 1)));
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        var summary = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        Assert.Equal(1000m, summary.TotalEarmarked);
        Assert.Equal(0m, summary.Unassigned);
        Assert.True(summary.TotalEarmarked <= summary.Balance);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_IsIdempotentWithinTheSameCycle()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);
        var afterFirst = context.SavingsGoals.Single().EarmarkedAmount;
        var second = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        // A second tap in the same cycle must not double-contribute.
        Assert.Equal(0m, second.TotalGranted);
        Assert.Equal(afterFirst, context.SavingsGoals.Single().EarmarkedAmount);
        Assert.Equal("2026-07", context.SavingsGoals.Single().CycleFundedKey);
    }

    [Fact]
    public async Task UndoCycleFundingAsync_RestoresEveryGoalAndIsIdempotent()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var first = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        var second = NewGoal("Laptop", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.AddRange(first, second);
        await context.SaveChangesAsync();
        var service = NewService(context);

        var funded = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);
        Assert.NotNull(funded.ActionId);
        Assert.All(context.SavingsGoals, goal => Assert.True(goal.EarmarkedAmount > 400m));

        var undone = await service.UndoCycleFundingAsync(funded.ActionId!);
        var retry = await service.UndoCycleFundingAsync(funded.ActionId!);

        Assert.Equal(SavingsGoalMutationStatus.Success, undone.Status);
        Assert.Equal(SavingsGoalMutationStatus.Success, retry.Status);
        Assert.All(context.SavingsGoals, goal =>
        {
            Assert.Equal(400m, goal.EarmarkedAmount);
            Assert.Null(goal.CycleFundedKey);
            Assert.Equal(0m, goal.CycleFundedAmount);
        });
        Assert.NotNull(context.SavingsGoalFundingActions.Single().ReversedAt);
    }

    [Fact]
    public async Task UndoCycleFundingAsync_RejectsAStaleGoalWithoutPartiallyRollingBack()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        var funded = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        goal.EarmarkedAmount += 25m;
        await context.SaveChangesAsync();
        var staleAmount = goal.EarmarkedAmount;

        var result = await service.UndoCycleFundingAsync(funded.ActionId!);

        Assert.Equal(SavingsGoalMutationStatus.Conflict, result.Status);
        Assert.Equal(staleAmount, goal.EarmarkedAmount);
        Assert.Null(context.SavingsGoalFundingActions.Single().ReversedAt);
    }

    [Fact]
    public async Task UndoCycleFundingAsync_RejectsAGoalThatMovedToAnotherBucket()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        var funded = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        // The earmark and cycle stamp are untouched, but the money now sits in Essentials. Undoing
        // the Rewards funding would release Essentials money it never set aside.
        goal.FundingBucket = SavingsGoalFundingBucket.Essentials;
        await context.SaveChangesAsync();
        var heldAmount = goal.EarmarkedAmount;

        var result = await service.UndoCycleFundingAsync(funded.ActionId!);

        Assert.Equal(SavingsGoalMutationStatus.Conflict, result.Status);
        Assert.Equal(heldAmount, goal.EarmarkedAmount);
        Assert.Null(context.SavingsGoalFundingActions.Single().ReversedAt);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_RefundsOnlyWhatWasReleasedAfterFunding()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);
        Assert.Equal(666.67m, context.SavingsGoals.Single().EarmarkedAmount);

        // Release 100 of what was just set aside, then fund again.
        await service.ContributeAsync(goal.Id, -100m);
        var second = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        // Exactly the released 100 comes back -- not another full per-cycle contribution.
        Assert.Equal(100m, second.TotalGranted);
        Assert.Equal(666.67m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_SkipsAGoalTheUserAlreadyToppedUpByHand()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var manual = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        var untouched = NewGoal("Laptop fund", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.AddRange(manual, untouched);
        await context.SaveChangesAsync();
        var service = NewService(context);

        // Cover this cycle's pace by hand first.
        await service.ContributeAsync(manual.Id, 266.67m);
        var result = await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        // Only the goal that had nothing this cycle receives anything.
        Assert.Equal(266.67m, result.TotalGranted);
        Assert.Equal(666.67m, context.SavingsGoals.Single(goal => goal.Id == manual.Id).EarmarkedAmount);
        Assert.Equal(666.67m, context.SavingsGoals.Single(goal => goal.Id == untouched.Id).EarmarkedAmount);
    }

    [Fact]
    public async Task FundCurrentCycleAsync_LeavesTheTallyAloneWhenThereIsNothingToGive()
    {
        await using var context = NewContext(rewardsBalance: 0m);
        context.SavingsGoals.Add(NewGoal("Car service", 1200m, earmarked: 0m, targetDate: new DateOnly(2026, 9, 20)));
        await context.SaveChangesAsync();

        var result = await NewService(context).FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        // Nothing was contributed, so nothing is recorded against the cycle -- the goal stays
        // fundable the moment money arrives, rather than being latched shut for the cycle.
        Assert.Equal(0m, result.TotalGranted);
        Assert.Null(context.SavingsGoals.Single().CycleFundedKey);
        Assert.Equal(0m, context.SavingsGoals.Single().CycleFundedAmount);
    }

    [Fact]
    public async Task GetPoolSummaryAsync_ReportsNothingOutstandingOnceEveryGoalIsPaced()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        context.SavingsGoals.Add(NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20)));
        await context.SaveChangesAsync();
        var service = NewService(context);

        var before = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        Assert.Equal(266.67m, before.OutstandingThisCycleTotal);

        await service.FundCurrentCycleAsync(SavingsGoalFundingBucket.Rewards);

        var after = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        // This is what the UI keys the funding action off, so it must go to zero once paced.
        Assert.Equal(0m, after.OutstandingThisCycleTotal);
        // The per-cycle requirement itself is unchanged -- only the outstanding part moved.
        Assert.True(after.RequiredPerCycleTotal > 0m);
    }

    [Fact]
    public async Task ContributeAsync_DoesNotLetAReleaseOfOlderMoneyInflateThisCycle()
    {
        // Earmarked in an earlier cycle: no tally for the current one.
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 800m, targetDate: new DateOnly(2026, 9, 20));
        goal.CycleFundedKey = "2026-06";
        goal.CycleFundedAmount = 800m;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.ContributeAsync(goal.Id, -300m);

        // The tally floors at zero rather than going negative, so the goal cannot claim more than
        // one cycle's pace when funding next runs. That pace is re-derived from the new position
        // (700 still needed over 3 cycles), not from the pre-release one.
        Assert.Equal(0m, context.SavingsGoals.Single().CycleFundedAmount);
        var summary = await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards);
        Assert.Equal(233.34m, summary.OutstandingThisCycleTotal);
    }

    [Fact]
    public async Task ContributeAsync_UndoingARelease_RestoresThisCyclesFunding()
    {
        // 500 set aside, only 100 of it this cycle. Releasing 300 empties the tally, so Undo must put
        // back the 100 it lost; counting all 300 as this cycle's would call the goal funded.
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1100m, earmarked: 500m, targetDate: new DateOnly(2026, 12, 20));
        goal.CycleFundedKey = "2026-07";
        goal.CycleFundedAmount = 100m;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        var before = (await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards)).OutstandingThisCycleTotal;

        var released = await service.ContributeAsync(goal.Id, -300m);
        Assert.Equal(-100m, released.AppliedCycleFunding);
        var undone = await service.ContributeAsync(
            goal.Id, -released.AppliedAmount!.Value, cycleFundingChange: -released.AppliedCycleFunding!.Value);

        Assert.Equal(SavingsGoalMutationStatus.Success, undone.Status);
        var stored = context.SavingsGoals.Single();
        Assert.Equal(500m, stored.EarmarkedAmount);
        Assert.Equal(100m, stored.CycleFundedAmount);
        Assert.Equal(before, (await service.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards)).OutstandingThisCycleTotal);
        Assert.True(before > 0m);
    }

    [Fact]
    public async Task ContributeAsync_RefusesARetryOfAMoveThatAlreadyHappened()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        var first = await service.ContributeAsync(goal.Id, 50m, expectedEarmarked: 400m);
        var retry = await service.ContributeAsync(goal.Id, 50m, expectedEarmarked: 400m);

        Assert.Equal(SavingsGoalMutationStatus.Success, first.Status);
        Assert.Equal(SavingsGoalMutationStatus.Conflict, retry.Status);
        Assert.Contains("450.00", retry.Message);
        Assert.Equal(450m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Theory]
    [InlineData(50, -10)]
    [InlineData(-50, 10)]
    [InlineData(50, 60)]
    public async Task ContributeAsync_RejectsACycleFundingChangeTheAmountCannotExplain(int amount, int change)
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 400m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).ContributeAsync(goal.Id, amount, cycleFundingChange: change);

        Assert.Equal(SavingsGoalMutationStatus.ContributionInvalid, result.Status);
        Assert.Equal(400m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task CompleteGoalAsync_SpendsTheEarmarkWithoutIncreasingFreeRewards()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var freeBefore = (await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards)).Unassigned;

        var result = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        var stored = context.SavingsGoals.Single();
        Assert.Equal(SavingsGoalStatus.Completed, stored.Status);
        Assert.Equal(0m, stored.EarmarkedAmount);
        Assert.NotNull(stored.CompletedAt);
        var transaction = Assert.Single(context.Transactions.Where(item => item.SavingsGoalId == goal.Id));
        Assert.Equal(-1200m, transaction.Amount);
        Assert.Equal("Rewards", transaction.LedgerCategory);
        Assert.Equal(goal.Id, transaction.SavingsGoalId);
        Assert.Equal(transaction.Id, stored.LastCompletionTransactionId);
        Assert.Single(context.SavingsGoalCompletions);
        // Balance and earmark fall together, so Done cannot turn already-spoken-for money into free cash.
        Assert.Equal(freeBefore, (await NewService(context).GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards)).Unassigned);
    }

    /// <summary>
    /// A commitment funded from Stability is spending the user planned. Nobody is asked whether to
    /// put it back, so it must not become money owed to the fund.
    /// </summary>
    [Fact]
    public async Task CompleteGoalAsync_FromStability_OwesNothingBackToTheFund()
    {
        await using var context = NewContext(rewardsBalance: 0m);
        context.FinancialSettings.Single().TargetStabilityFund = 10000m;
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = "acct-stability",
            Name = "Stability account",
            Bucket = "Stability",
            Kind = LedgerAccountKind.Bank,
        });
        context.Transactions.Add(new Transaction
        {
            Id = "tx-stability-seed",
            Date = Today.ToDateTime(TimeOnly.MinValue),
            Description = "Fund",
            Category = "Other",
            LedgerCategory = "Stability",
            Amount = 5000m,
            AccountId = "acct-stability",
        });
        var goal = NewGoal("Roof", 600m, earmarked: 600m, targetDate: new DateOnly(2026, 9, 20));
        goal.FundingBucket = SavingsGoalFundingBucket.Stability;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).CompleteGoalAsync(goal.Id, "acct-stability");

        Assert.Equal(SavingsGoalMutationStatus.Success, result.Status);
        Assert.Equal(StabilityReloadIntent.NotRequired, result.CompletionTransaction!.StabilityReloadIntent);
        var state = await new StabilityRecoveryService(context, new CycleBalanceService(context))
            .GetStabilityStateAsync(context.FinancialSettings.Single(), Today);
        Assert.Equal(4400m, state.CurrentBalance);
        Assert.Equal(0m, state.OutstandingObligation);
    }

    [Fact]
    public async Task CompleteGoalAsync_RejectsAnEarmarkThatEarlierRewardsSpendingLeftUnderBacked()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Car service", 800m, earmarked: 800m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        context.Transactions.Add(new Transaction
        {
            Id = "unplanned-reward-spend",
            Date = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc),
            PostedAt = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc),
            Description = "Unplanned reward spend",
            Category = "Other",
            LedgerCategory = "Rewards",
            Amount = -300m,
            AccountId = "acct-rewards",
        });
        await context.SaveChangesAsync();

        var result = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");

        Assert.Equal(SavingsGoalMutationStatus.ExceedsAvailable, result.Status);
        Assert.Contains("Restore 100.00", result.Message);
        Assert.Equal(800m, context.SavingsGoals.Single().EarmarkedAmount);
        Assert.Empty(context.Transactions.Where(transaction => transaction.SavingsGoalId == goal.Id));
    }

    [Fact]
    public async Task CompleteGoalAsync_RollsARecurringGoalForwardInsteadOfClosingIt()
    {
        await using var context = NewContext(rewardsBalance: 5000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 9, 20));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 3;
        goal.CycleFundedKey = "2026-07";
        goal.CycleFundedAmount = 400m;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");

        var stored = context.SavingsGoals.Single();
        Assert.Equal(SavingsGoalStatus.Active, stored.Status);
        Assert.Equal(0m, stored.EarmarkedAmount);
        // Rolled from the deadline that just passed, so quarterly stays on its quarter boundaries.
        Assert.Equal(new DateTime(2026, 12, 20), stored.TargetDate.Date);
        // Cleared so the new period can be funded immediately rather than waiting a cycle.
        Assert.Null(stored.CycleFundedKey);
        Assert.Equal(0m, stored.CycleFundedAmount);
    }

    [Fact]
    public async Task CompleteGoalAsync_PreservesTheOriginalDayAcrossShortMonths()
    {
        await using var context = NewContext(rewardsBalance: 5000m);
        var goal = NewGoal("Month end service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 7, 31));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 1;
        var service = NewService(context, new DateOnly(2026, 7, 15));
        var created = await service.CreateGoalAsync(goal);
        Assert.Equal(SavingsGoalMutationStatus.Success, created.Status);
        Assert.Equal(31, created.Goal!.RecurrenceDayOfMonth);

        await service.CompleteGoalAsync(goal.Id, "acct-rewards");
        Assert.Equal(new DateTime(2026, 8, 31), context.SavingsGoals.Single().TargetDate.Date);
        Assert.Equal(31, context.SavingsGoals.Single().RecurrenceDayOfMonth);

        await service.ContributeAsync(goal.Id, 1200m);
        await NewService(context, new DateOnly(2026, 9, 1)).CompleteGoalAsync(goal.Id, "acct-rewards");
        Assert.Equal(new DateTime(2026, 9, 30), context.SavingsGoals.Single().TargetDate.Date);

        await NewService(context, new DateOnly(2026, 10, 1)).ContributeAsync(goal.Id, 1200m);
        await NewService(context, new DateOnly(2026, 10, 1)).CompleteGoalAsync(goal.Id, "acct-rewards");
        // The September clamp does not permanently turn the 31st into the 30th.
        Assert.Equal(new DateTime(2026, 10, 31), context.SavingsGoals.Single().TargetDate.Date);
    }

    [Fact]
    public async Task CompleteGoalAsync_SkipsAllMissedRecurringPeriods()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Overdue quarterly service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 1, 15));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 3;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        await NewService(context, new DateOnly(2026, 7, 15)).CompleteGoalAsync(goal.Id, "acct-rewards");

        // Jan -> Apr -> Jul are already missed (including today's deadline), so one completion
        // advances the active goal to the next actionable quarter.
        Assert.Equal(new DateTime(2026, 10, 15), context.SavingsGoals.Single().TargetDate.Date);
    }

    [Fact]
    public async Task CompleteGoalAsync_RejectsAnAlreadyCompletedGoal()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 0m, targetDate: new DateOnly(2026, 9, 20));
        goal.Status = SavingsGoalStatus.Completed;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");

        Assert.Equal(SavingsGoalMutationStatus.AlreadyCompleted, result.Status);
    }

    [Fact]
    public async Task CompleteGoalAsync_RejectsAGoalWithNothingSetAside()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 0m, targetDate: new DateOnly(2026, 9, 20));
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");

        Assert.Equal(SavingsGoalMutationStatus.NothingEarmarked, result.Status);
        Assert.DoesNotContain(context.Transactions, transaction => transaction.SavingsGoalId == goal.Id);
    }

    [Fact]
    public async Task DeletingACompletionTransaction_RestoresTheRecurringGoalAndItsDate()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 9, 20));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 3;
        goal.CycleFundedKey = "2026-07";
        goal.CycleFundedAmount = 400m;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var completed = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");
        var transactionId = completed.CompletionTransaction!.Id;
        var occurrenceService = new RecurringOccurrenceService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance);
        var cycleBalanceService = new CycleBalanceService(context);
        var persistence = new TransactionPersistenceService(
            context,
            cycleBalanceService,
            occurrenceService,
            new Services.Stability.StabilityRecoveryService(context, cycleBalanceService));

        var deleted = await persistence.DeleteTransactionAsync(transactionId);

        Assert.Equal(TransactionMutationStatus.Deleted, deleted.Status);
        var restored = context.SavingsGoals.Single();
        Assert.Equal(SavingsGoalStatus.Active, restored.Status);
        Assert.Equal(new DateTime(2026, 9, 20), restored.TargetDate.Date);
        Assert.Equal(1200m, restored.EarmarkedAmount);
        Assert.Equal("2026-07", restored.CycleFundedKey);
        Assert.Equal(400m, restored.CycleFundedAmount);
        Assert.Null(restored.LastCompletionTransactionId);
        Assert.DoesNotContain(context.Transactions, transaction => transaction.Id == transactionId);
        var reversal = Assert.Single(context.SavingsGoalCompletions);
        Assert.NotNull(reversal.ReversedAt);
        Assert.Equal(transactionId, reversal.TransactionId);
    }

    [Theory]
    [InlineData("Legacy")]
    [InlineData("Unknown")]
    public async Task DeletingCompletionCannotReopenAnUnsupportedFundingBucket(string formerBucket)
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, new DateOnly(2026, 9, 20), earmarked: 1200m);
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var completed = await NewService(context).CompleteGoalAsync(goal.Id, "acct-rewards");
        var id = completed.CompletionTransaction!.Id;
        // Simulate a retained completion from before the funding policy changed.
        context.SavingsGoals.Single().FundingBucket = formerBucket;
        await context.SaveChangesAsync();
        var balances = new CycleBalanceService(context);
        var persistence = new TransactionPersistenceService(context, balances,
            new RecurringOccurrenceService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance),
            new Services.Stability.StabilityRecoveryService(context, balances));

        var result = await persistence.DeleteTransactionAsync(id);

        Assert.Equal(TransactionMutationStatus.Conflict, result.Status);
        Assert.Equal(SavingsGoalStatus.Completed, context.SavingsGoals.Single().Status);
        Assert.Null(context.SavingsGoalCompletions.Single().ReversedAt);
        Assert.Contains(context.Transactions, transaction => transaction.Id == id);
    }

    [Fact]
    public async Task CompleteGoalAsync_ReplayedWithSameTransactionId_ReturnsOriginalSettlement()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, new DateOnly(2026, 9, 20), earmarked: 1200m);
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        const string transactionId = "tx-stable-completion";
        var postedAt = new DateTime(2026, 8, 22, 4, 0, 0, DateTimeKind.Utc);

        var first = await service.CompleteGoalAsync(goal.Id, "acct-rewards", transactionId, postedAt, default);
        var replay = await service.CompleteGoalAsync(goal.Id, "acct-rewards", transactionId, postedAt, default);

        Assert.Equal(SavingsGoalMutationStatus.Success, first.Status);
        Assert.Equal(SavingsGoalMutationStatus.Success, replay.Status);
        Assert.Equal(transactionId, replay.CompletionTransaction!.Id);
        Assert.Single(context.Transactions, transaction => transaction.Id == transactionId);
        Assert.Single(context.SavingsGoalCompletions, completion => completion.TransactionId == transactionId);
    }

    [Fact]
    public async Task RestoreDeletedGoalAsync_PreservesEarmarkAndCycleFundingAndDedupesReplay()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var snapshot = NewGoal("Car service", 1200m, new DateOnly(2026, 9, 20), earmarked: 700m);
        snapshot.ClientKey = "undo-delete-goal-7";
        snapshot.CycleFundedKey = "2026-08";
        snapshot.CycleFundedAmount = 400m;
        snapshot.CreatedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService(context);

        var restored = await service.RestoreDeletedGoalAsync(snapshot);
        var replay = await service.RestoreDeletedGoalAsync(new SavingsGoal
        {
            ClientKey = snapshot.ClientKey,
            Name = snapshot.Name,
            TargetAmount = snapshot.TargetAmount,
            EarmarkedAmount = snapshot.EarmarkedAmount,
            TargetDate = snapshot.TargetDate,
            Priority = snapshot.Priority,
            FundingBucket = snapshot.FundingBucket,
        });

        Assert.Equal(SavingsGoalMutationStatus.Success, restored.Status);
        Assert.Equal(restored.Goal!.Id, replay.Goal!.Id);
        Assert.Equal(700m, restored.Goal.EarmarkedAmount);
        Assert.Equal("2026-08", restored.Goal.CycleFundedKey);
        Assert.Equal(400m, restored.Goal.CycleFundedAmount);
        Assert.Single(context.SavingsGoals);
    }

    // A commitment set for the 31st sits on 28 February for one round. Deleting it and pressing Undo
    // must not turn it into one that repeats on the 28th for good.
    [Theory]
    [InlineData(31, 31)]
    [InlineData(15, 28)]
    [InlineData(null, 28)]
    public async Task RestoreDeletedGoalAsync_KeepsTheDayItRepeatsOn(int? sent, int expected)
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var snapshot = NewGoal("Rent review", 1200m, new DateOnly(2027, 2, 28), earmarked: 0m);
        snapshot.ClientKey = "undo-delete-month-end";
        snapshot.IsRecurring = true;
        snapshot.RecurrenceMonths = 1;
        snapshot.RecurrenceDayOfMonth = sent;

        var restored = await NewService(context).RestoreDeletedGoalAsync(snapshot);

        Assert.Equal(SavingsGoalMutationStatus.Success, restored.Status);
        Assert.Equal(expected, restored.Goal!.RecurrenceDayOfMonth);
    }

    [Fact]
    public void AGoalSentToTheClientCarriesTheDayItRepeatsOn()
    {
        var goal = NewGoal("Rent review", 1200m, new DateOnly(2027, 2, 28));
        goal.RecurrenceDayOfMonth = 31;

        Assert.Equal(31, FinancialAppApi.Controllers.SavingsGoalsController.MapToDto(goal).RecurrenceDayOfMonth);
    }

    [Fact]
    public async Task DeletingACompletionTransaction_RejectsOverwritingNewerGoalFunding()
    {
        await using var context = NewContext(rewardsBalance: 3000m);
        var goal = NewGoal("Car service", 1200m, earmarked: 1200m, targetDate: new DateOnly(2026, 9, 20));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 3;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        var completed = await service.CompleteGoalAsync(goal.Id, "acct-rewards");
        await service.ContributeAsync(goal.Id, 100m);
        var occurrenceService = new RecurringOccurrenceService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance);
        var cycleBalanceService = new CycleBalanceService(context);
        var persistence = new TransactionPersistenceService(
            context,
            cycleBalanceService,
            occurrenceService,
            new Services.Stability.StabilityRecoveryService(context, cycleBalanceService));

        var deleted = await persistence.DeleteTransactionAsync(completed.CompletionTransaction!.Id);

        Assert.Equal(TransactionMutationStatus.Conflict, deleted.Status);
        Assert.Contains("can no longer restore", deleted.Message);
        Assert.Contains(context.Transactions, transaction => transaction.Id == completed.CompletionTransaction.Id);
        Assert.Equal(100m, context.SavingsGoals.Single().EarmarkedAmount);
    }

    [Fact]
    public async Task GetGoalsAsync_ListsActiveGoalsInFundingOrderWithCompletedOnesLast()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var low = NewGoal("Low", 100m, earmarked: 0m, targetDate: new DateOnly(2026, 8, 1));
        low.Priority = "Low";
        var high = NewGoal("High", 100m, earmarked: 0m, targetDate: new DateOnly(2030, 1, 1));
        high.Priority = "High";
        var done = NewGoal("Done", 100m, earmarked: 0m, targetDate: new DateOnly(2026, 6, 1));
        done.Status = SavingsGoalStatus.Completed;
        done.CompletedAt = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        context.SavingsGoals.AddRange(low, high, done);
        await context.SaveChangesAsync();

        var goals = await NewService(context).GetGoalsAsync();

        Assert.Equal(["High", "Low", "Done"], goals.Select(goal => goal.Name).ToArray());
    }

    [Fact]
    public async Task GetBucketBalanceAsync_CarriesTheOpeningBalanceForwardAndAddsThisCyclesMovement()
    {
        await using var context = NewContext(rewardsBalance: 0m);
        // Closing balance of the cycle before the current one (July 2026 with cycleDay 1).
        context.CycleBalances.Add(new CycleBalance
        {
            Year = 2026,
            MonthIndex = 6,
            RewardsBalance = 800m
        });
        context.Transactions.Add(new Transaction
        {
            Id = "tx-current",
            Date = new DateTime(2026, 7, 10),
            Description = "Rewards allocation",
            Category = "Other",
            LedgerCategory = "Rewards",
            Amount = 250m,
            AccountId = "acct-rewards"
        });
        await context.SaveChangesAsync();

        var balance = await NewService(context).GetBucketBalanceAsync(SavingsGoalFundingBucket.Rewards, cycleDay: 1);

        Assert.Equal(1050m, balance);
    }

    // Seeds the pool by crediting the current cycle's Rewards ledger, which is exactly how the real
    // balance arises -- so the invariant is exercised against the same number the dashboard shows.
    private static AppDbContext NewContext(decimal rewardsBalance)
    {
        var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = "acct-rewards",
            Name = "Rewards account",
            Bucket = "Rewards",
            Kind = LedgerAccountKind.EWallet,
        });
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = "acct-essentials",
            Name = "Essentials account",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank,
        });
        if (rewardsBalance != 0m)
        {
            context.Transactions.Add(new Transaction
            {
                Id = "tx-rewards-seed",
                Date = Today.ToDateTime(TimeOnly.MinValue),
                Description = "Rewards allocation",
                Category = "Other",
                LedgerCategory = "Rewards",
                Amount = rewardsBalance,
                AccountId = "acct-rewards",
            });
        }
        context.SaveChanges();
        return context;
    }

    private static SavingsGoalService NewService(AppDbContext context, DateOnly? today = null)
    {
        var configuration = TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC"));
        var clockDate = today ?? Today;
        var timeProvider = new FixedTimeProvider(
            new DateTimeOffset(clockDate.ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero));
        return new SavingsGoalService(
            context,
            new CycleBalanceService(context),
            new FinancialClock(configuration, timeProvider));
    }

    private static SavingsGoal NewGoal(
        string name,
        decimal target,
        DateOnly targetDate,
        decimal earmarked = 0m,
        string? clientKey = null,
        string fundingBucket = SavingsGoalFundingBucket.Rewards)
    {
        return new SavingsGoal
        {
            Name = name,
            TargetAmount = target,
            EarmarkedAmount = earmarked,
            TargetDate = targetDate.ToDateTime(TimeOnly.MinValue),
            Priority = "Medium",
            ClientKey = clientKey,
            FundingBucket = fundingBucket,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
    }

    [Fact]
    public async Task CompleteGoalAsync_ExposesPreviousEarmarkedAmountAsCompletedAmount()
    {
        await using var context = NewContext(rewardsBalance: 4000m);
        var goal = NewGoal("Camera", 3000m, new DateOnly(2026, 9, 20), earmarked: 2240m);
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);

        var complete = await service.CompleteGoalAsync(goal.Id, "acct-rewards");

        Assert.Equal(SavingsGoalMutationStatus.Success, complete.Status);
        Assert.Equal(2240m, complete.Goal!.CompletedAmount);

        var loaded = await service.GetGoalsAsync();
        var completed = Assert.Single(loaded);
        Assert.Equal(2240m, completed.CompletedAmount);
    }

    [Fact]
    public async Task UpdateGoalAsync_LeavesARoundCompletedOnAnotherDevice()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Insurance", 300m, new DateOnly(2026, 7, 10), earmarked: 300m);
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 12;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        SavingsGoal AsLastSeen(string name)
        {
            var copy = NewGoal(name, 300m, new DateOnly(2026, 7, 10));
            copy.Id = goal.Id;
            copy.IsRecurring = true;
            copy.RecurrenceMonths = 12;
            return copy;
        }
        await service.CompleteGoalAsync(goal.Id, "acct-rewards");

        await service.UpdateGoalAsync(goal.Id, AsLastSeen("Car insurance"), seen: AsLastSeen("Insurance"));

        var saved = context.SavingsGoals.Single();
        Assert.Equal("Car insurance", saved.Name);
        Assert.Equal(new DateTime(2027, 7, 10), saved.TargetDate);
    }

    [Fact]
    public async Task UpdateGoalAsync_UndoingANewDeadlinePutsBackTheDayItRepeatsOn()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Rent top-up", 300m, new DateOnly(2027, 2, 28));
        goal.IsRecurring = true;
        goal.RecurrenceMonths = 1;
        goal.RecurrenceDayOfMonth = 31;
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();
        var service = NewService(context);
        SavingsGoal With(DateOnly date, int? repeatsOn)
        {
            var copy = NewGoal("Rent top-up", 300m, date);
            copy.Id = goal.Id;
            copy.IsRecurring = true;
            copy.RecurrenceMonths = 1;
            copy.RecurrenceDayOfMonth = repeatsOn;
            return copy;
        }

        await service.UpdateGoalAsync(goal.Id, With(new DateOnly(2027, 3, 5), null));
        Assert.Equal(5, context.SavingsGoals.Single().RecurrenceDayOfMonth);
        await service.UpdateGoalAsync(goal.Id, With(new DateOnly(2027, 2, 28), 31), seen: With(new DateOnly(2027, 3, 5), null));

        Assert.Equal(31, context.SavingsGoals.Single().RecurrenceDayOfMonth);
    }

    [Fact]
    public async Task DeleteGoalAsync_AnswersWithWhatWasSetAside()
    {
        await using var context = NewContext(rewardsBalance: 1000m);
        var goal = NewGoal("Laptop", 900m, new DateOnly(2026, 12, 1), earmarked: 250m);
        context.SavingsGoals.Add(goal);
        await context.SaveChangesAsync();

        var result = await NewService(context).DeleteGoalAsync(goal.Id);

        Assert.Equal(250m, result.Goal!.EarmarkedAmount);
        Assert.Empty(context.SavingsGoals);
    }

    [Fact]
    public async Task CreateGoalAsync_RefusesANameTooLongToStore()
    {
        await using var context = NewContext(rewardsBalance: 1000m);

        var result = await NewService(context).CreateGoalAsync(NewGoal(new string('x', 201), 100m, new DateOnly(2026, 12, 1)));

        Assert.Equal(SavingsGoalMutationStatus.NameRequired, result.Status);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
