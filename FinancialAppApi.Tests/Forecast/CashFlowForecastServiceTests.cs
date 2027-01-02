using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Forecast;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests.Forecast;

public sealed class CashFlowForecastServiceTests
{
    // Cycle day 28: today sits in the cycle that ends on 27 November.
    private static readonly DateOnly Today = new(2026, 11, 23);

    private static FinancialClock Clock() => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTimeProvider(new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero)));

    private static CashFlowForecastService NewService(AppDbContext context)
    {
        var clock = Clock();
        var accounts = new LedgerAccountService(
            context, new LedgerAccountBalanceService(context), new CycleBalanceService(context), clock);
        return new CashFlowForecastService(
            context, accounts, new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance), clock);
    }

    private static CashFlowScenario Scenario(
        int cycles = 2,
        decimal? income = null,
        IReadOnlyList<CashFlowScenarioItem>? items = null,
        IReadOnlyCollection<string>? skipped = null) =>
        new(cycles, income, null, items ?? [], skipped ?? []);

    private static AppDbContext Seed(bool active = true)
    {
        var context = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(context);
        context.FinancialSettings.Add(new FinancialSetting { UserId = TestHelpers.DefaultUserId, CycleDay = 28, TargetStabilityFund = 10000m });
        context.Transactions.Add(new Transaction
        {
            Id = "salary",
            UserId = TestHelpers.DefaultUserId,
            Date = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            PostedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            Description = "Opening",
            Category = "Opening",
            LedgerCategory = "Essentials",
            Amount = 3000m,
            AccountId = TestHelpers.AccountIdFor("Essentials"),
        });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "gym",
            UserId = TestHelpers.DefaultUserId,
            Name = "Gym",
            Amount = 170m,
            Frequency = "Monthly",
            Category = "Health",
            LedgerCategory = "Essentials",
            AccountId = TestHelpers.AccountIdFor("Essentials"),
            DueDate = 5,
            StartDate = "2026-01-05",
            Active = active,
        });
        context.SaveChanges();
        return context;
    }

    [Fact]
    public async Task Forecast_StartsFromRealBalances_AndTakesEachUpcomingBill()
    {
        await using var context = Seed();

        var response = await NewService(context).ForecastAsync(Scenario(), CancellationToken.None);

        var cycles = response.Forecast.Cycles;
        Assert.Equal(3, cycles.Count);
        Assert.True(cycles[0].IsCurrent);
        Assert.Equal(Today, cycles[0].Start);
        Assert.Equal(3000m, cycles[0].Opening["Essentials"]);
        // The gym bill on 5 Dec and 5 Jan each leave Essentials; none falls in the rest of November.
        Assert.Empty(cycles[0].Lines);
        var decemberBill = Assert.Single(cycles[1].Lines);
        Assert.Equal(new DateOnly(2026, 12, 5), decemberBill.Date);
        Assert.Equal(-170m, decemberBill.Amount);
        Assert.Equal(CashFlowForecastService.BillKey("gym", new DateOnly(2026, 12, 5)), decemberBill.SourceId);
        Assert.Equal(2660m, cycles[2].Closing["Essentials"]);
        Assert.False(response.Forecast.IncomeKnown);
    }

    [Fact]
    public async Task SkippedBills_AndPausedBills_AreLeftOut()
    {
        await using var context = Seed();
        var skipped = new[] { CashFlowForecastService.BillKey("gym", new DateOnly(2026, 12, 5)) };

        var response = await NewService(context).ForecastAsync(Scenario(skipped: skipped), CancellationToken.None);

        Assert.Empty(response.Forecast.Cycles[1].Lines);
        Assert.Single(response.Forecast.Cycles[2].Lines);
        var named = Assert.Single(response.SkippedBills);
        Assert.Equal("Gym", named.Label);
        Assert.Equal(skipped[0], named.SourceId);

        await using var paused = Seed(active: false);
        var pausedResponse = await NewService(paused).ForecastAsync(Scenario(), CancellationToken.None);
        Assert.All(pausedResponse.Forecast.Cycles, cycle => Assert.Empty(cycle.Lines));
    }

    [Fact]
    public async Task TrackedOccurrences_OweOnlyWhatIsLeft()
    {
        await using var context = Seed();
        context.RecurringPaymentOccurrences.AddRange(
            new RecurringPaymentOccurrence
            {
                Id = "occ-dec",
                UserId = TestHelpers.DefaultUserId,
                RecurringPaymentId = "gym",
                OccurrenceDate = new DateOnly(2026, 12, 5),
                Name = "Gym",
                Status = RecurringOccurrenceStatus.Paid,
            },
            // Overdue and unpaid in the current cycle: still owed, so it lands on today.
            new RecurringPaymentOccurrence
            {
                Id = "occ-nov",
                UserId = TestHelpers.DefaultUserId,
                RecurringPaymentId = "gym",
                OccurrenceDate = new DateOnly(2026, 11, 5),
                Name = "Gym",
                Status = RecurringOccurrenceStatus.Pending,
            });
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(), CancellationToken.None);

        var overdue = Assert.Single(response.Forecast.Cycles[0].Lines);
        Assert.Equal(Today, overdue.Date);
        Assert.Empty(response.Forecast.Cycles[1].Lines);
    }

    [Fact]
    public async Task AnOverduePartialFromAPreviousCycle_ProjectsItsRemainderToday()
    {
        await using var context = Seed();
        var due = new DateOnly(2026, 10, 5);
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-oct",
            UserId = TestHelpers.DefaultUserId,
            RecurringPaymentId = "gym",
            OccurrenceDate = due,
            Name = "Gym",
            ScheduledAmount = 200m,
            Status = RecurringOccurrenceStatus.PartiallyPaid,
        });
        context.Transactions.Add(new Transaction
        {
            Id = "gym-partial",
            UserId = TestHelpers.DefaultUserId,
            Date = due.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            PostedAt = due.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            Description = "Partial payment",
            Category = "Health",
            LedgerCategory = "Essentials",
            Amount = -50m,
            AccountId = TestHelpers.AccountIdFor("Essentials"),
            RecurringPaymentId = "gym",
            RecurringOccurrenceDate = due,
        });
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(), CancellationToken.None);

        var overdue = Assert.Single(response.Forecast.Cycles[0].Lines);
        Assert.Equal(Today, overdue.Date);
        Assert.Equal(-150m, overdue.Amount);
        Assert.Equal(CashFlowForecastService.BillKey("gym", due), overdue.SourceId);
    }

    [Fact]
    public async Task ScenarioItems_AreEvaluated_WithoutWritingAnything()
    {
        await using var context = Seed();
        var items = new[] { new CashFlowScenarioItem(new DateOnly(2026, 12, 10), -1800m, "essentials", " Tooth crown ") };
        // The derived cycle cache may be filled, as on any dashboard read; no record may change.
        int Records() => context.ChangeTracker.Entries().Count(entry => entry.Entity is not CycleBalance);
        var before = Records();

        var response = await NewService(context).ForecastAsync(Scenario(income: 4800m, items: items), CancellationToken.None);

        var crown = Assert.Single(response.Forecast.Cycles[1].Lines, line => line.Kind == ForecastItemKinds.Scenario && line.Amount < 0);
        Assert.Equal("Tooth crown", crown.Label);
        Assert.Equal("Essentials", crown.Bucket);
        Assert.Equal(0, context.Transactions.Count(transaction => transaction.Id != "salary"));
        Assert.Equal(before, Records());
        Assert.False(context.ChangeTracker.HasChanges());
    }

    private static void AddLoan(AppDbContext context, string interestMethod, decimal principal, decimal rate, int term, decimal billAmount)
    {
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "loan-bill",
            UserId = TestHelpers.DefaultUserId,
            Name = "Car loan",
            Amount = billAmount,
            Frequency = "Monthly",
            Category = "Transport",
            LedgerCategory = "Essentials",
            AccountId = TestHelpers.AccountIdFor("Essentials"),
            DueDate = 1,
            StartDate = "2026-11-01",
            Active = true,
        });
        context.Loans.Add(new Loan
        {
            Id = "loan",
            UserId = TestHelpers.DefaultUserId,
            Name = "Car loan",
            RecurringPaymentId = "loan-bill",
            OpeningPrincipal = principal,
            TrackingStartDate = new DateOnly(2026, 11, 1),
            AnnualRatePercent = rate,
            TermPeriods = term,
            InterestMethod = interestMethod,
            ScheduleStatus = LoanScheduleStatus.Complete,
            ScheduleFrequency = "Monthly",
            ScheduleDueDay = 1,
            ScheduleStartDate = new DateOnly(2026, 11, 1),
        });
    }

    private static void AddLoanPayment(AppDbContext context, DateOnly occurrence, decimal amount)
    {
        context.Transactions.Add(new Transaction
        {
            Id = $"loan-paid-{occurrence:yyyyMMdd}",
            UserId = TestHelpers.DefaultUserId,
            Date = occurrence.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            PostedAt = occurrence.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            Description = "Car loan",
            Category = "Transport",
            LedgerCategory = "Essentials",
            Amount = -amount,
            AccountId = TestHelpers.AccountIdFor("Essentials"),
            RecurringPaymentId = "loan-bill",
            RecurringOccurrenceDate = occurrence,
        });
    }

    [Fact]
    public async Task LoanInstalments_EndWithTheLoansOwnFinalPayment_AndStopOncePaidOff()
    {
        await using var context = Seed();
        // 1,000 over three interest-free instalments of 333.33; paying 500 first leaves 500, so the
        // loan ends with 166.67 on 1 January even though the bill itself has no end date.
        AddLoan(context, LoanInterestMethod.ReducingBalance, 1000m, 0m, 3, 333.33m);
        AddLoanPayment(context, new DateOnly(2026, 11, 1), 500m);
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(cycles: 4), CancellationToken.None);

        var loanLines = response.Forecast.Cycles
            .SelectMany(cycle => cycle.Lines)
            .Where(line => line.SourceId?.StartsWith("loan-bill:", StringComparison.Ordinal) == true)
            .ToList();
        Assert.Equal(
            [(new DateOnly(2026, 12, 1), -333.33m), (new DateOnly(2027, 1, 1), -166.67m)],
            loanLines.Select(line => (line.Date, line.Amount)).ToList());
    }

    [Fact]
    public async Task ALoanBillMovedToALaterDay_StillEndsWithTheLoansOwnFinalPayment()
    {
        await using var context = Seed();
        AddLoan(context, LoanInterestMethod.ReducingBalance, 1000m, 0m, 3, 333.33m);
        AddLoanPayment(context, new DateOnly(2026, 11, 1), 500m);
        var bill = context.RecurringPayments.Local.Single(payment => payment.Id == "loan-bill");
        bill.StartDate = "2026-11-20";
        bill.DueDate = 20;
        bill.OccurrenceTrackingStartDate = new DateOnly(2026, 12, 1);
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(cycles: 4), CancellationToken.None);

        Assert.Equal(
            [(new DateOnly(2026, 12, 20), -333.33m), (new DateOnly(2027, 1, 20), -166.67m)],
            response.Forecast.Cycles.SelectMany(cycle => cycle.Lines)
                .Where(line => line.SourceId?.StartsWith("loan-bill:", StringComparison.Ordinal) == true)
                .Select(line => (line.Date, line.Amount)).ToList());
    }

    [Fact]
    public async Task ABillPaidThenMovedLaterInTheMonth_IsNotForecastTwiceForIt()
    {
        await using var context = Seed();
        var gym = context.RecurringPayments.Single();
        gym.StartDate = "2026-11-25";
        gym.DueDate = 25;
        gym.OccurrenceTrackingStartDate = new DateOnly(2026, 12, 1);
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(), CancellationToken.None);

        Assert.Equal(
            [new DateOnly(2026, 12, 25), new DateOnly(2027, 1, 25)],
            response.Forecast.Cycles.SelectMany(cycle => cycle.Lines).Select(line => line.Date).ToList());
    }

    [Fact]
    public async Task InterestOnlyLoan_ForecastsItsRemainingBalance_OnTheLastInstalment()
    {
        await using var context = Seed();
        // 1,200 at 12% interest-only over three months: 12 a month, then the 1,200 itself is due.
        AddLoan(context, LoanInterestMethod.InterestOnly, 1200m, 12m, 3, 12m);
        AddLoanPayment(context, new DateOnly(2026, 11, 1), 12m);
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(cycles: 4), CancellationToken.None);

        var loanLines = response.Forecast.Cycles
            .SelectMany(cycle => cycle.Lines)
            .Where(line => line.SourceId?.StartsWith("loan-bill:", StringComparison.Ordinal) == true)
            .ToList();
        Assert.Equal(
            [
                (new DateOnly(2026, 12, 1), -12m, "Car loan"),
                (new DateOnly(2027, 1, 1), -12m, "Car loan"),
                (new DateOnly(2027, 1, 1), -1200m, "Car loan final balance"),
            ],
            loanLines.Select(line => (line.Date, line.Amount, line.Label)).OrderBy(line => line.Date).ThenBy(line => line.Label).ToList());
        var final = loanLines.Single(line => line.Amount == -1200m);
        Assert.Equal(CashFlowForecastService.FinalBalanceKey("loan-bill", new DateOnly(2027, 1, 1)), final.SourceId);

        // The final balance is a bill like any other: it can be skipped from the scenario.
        var skipped = await NewService(context).ForecastAsync(
            Scenario(cycles: 4, skipped: [final.SourceId!]), CancellationToken.None);
        Assert.Equal(-1200m, Assert.Single(skipped.SkippedBills).Amount);
    }

    [Fact]
    public async Task LoanWithoutACompleteSchedule_KeepsTheBillAmount()
    {
        await using var context = Seed();
        AddLoan(context, LoanInterestMethod.ReducingBalance, 1000m, 0m, 3, 333.33m);
        context.Loans.Local.Single().ScheduleStatus = LoanScheduleStatus.Incomplete;
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(cycles: 4), CancellationToken.None);

        var loanLines = response.Forecast.Cycles.SelectMany(cycle => cycle.Lines)
            .Where(line => line.SourceId?.StartsWith("loan-bill:", StringComparison.Ordinal) == true)
            .ToList();
        Assert.Equal(4, loanLines.Count);
        Assert.All(loanLines, line => Assert.Equal(-333.33m, line.Amount));
    }

    [Theory]
    [InlineData(-1, "Income must be zero or more.")]
    [InlineData(100_000_001, "Income must be 100,000,000 or less.")]
    public void Validate_NamesTheRuleAnIncomeBreaks(int income, string message)
    {
        Assert.Equal(message, CashFlowForecastService.Validate(new CashFlowScenario(4, income, null, [], [])));
        Assert.Equal(message.Replace("Income", "Everyday spending"),
            CashFlowForecastService.Validate(new CashFlowScenario(4, null, income, [], [])));
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(13, null, null)]
    [InlineData(4, -1, null)]
    [InlineData(4, null, "Savings")]
    public void Validate_RejectsOutOfRangeScenarios(int cycles, int? income, string? bucket)
    {
        var items = bucket is null ? [] : new[] { new CashFlowScenarioItem(Today, -10m, bucket, "Thing") };

        Assert.NotNull(CashFlowForecastService.Validate(new CashFlowScenario(cycles, income, null, items, [])));
    }

    [Fact]
    public void Validate_RejectsNegativeIncomeItems_AndAcceptsAPlainScenario()
    {
        var negativeIncome = new[] { new CashFlowScenarioItem(Today, -10m, null, "Refund") };

        Assert.NotNull(CashFlowForecastService.Validate(new CashFlowScenario(4, null, null, negativeIncome, [])));
        Assert.Null(CashFlowForecastService.Validate(new CashFlowScenario(4, 4800m, 600m, [], [])));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static SavingsGoal Commitment(string bucket, decimal target, decimal earmarked, DateOnly due, string status = SavingsGoalStatus.Active) => new()
    {
        UserId = TestHelpers.DefaultUserId,
        Name = "Insurance",
        FundingBucket = bucket,
        TargetAmount = target,
        EarmarkedAmount = earmarked,
        TargetDate = due.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        Status = status,
    };

    [Fact]
    public async Task Commitments_AreHeldAtTheirOwnPace_AndCompletedOnesAreNot()
    {
        await using var context = Seed(active: false);
        // Due in the cycle that starts 28 December: three cycles counting this one, so 100 each.
        context.SavingsGoals.AddRange(
            Commitment("Essentials", target: 400m, earmarked: 100m, due: new DateOnly(2027, 1, 10)),
            Commitment("Essentials", target: 900m, earmarked: 0m, due: new DateOnly(2027, 1, 10), SavingsGoalStatus.Completed));
        await context.SaveChangesAsync();

        var cycles = (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).Forecast.Cycles;

        Assert.Equal([200m, 300m, 400m], cycles.Select(cycle => cycle.Committed["Essentials"]));
        Assert.All(cycles, cycle => Assert.Equal(3000m, cycle.Closing["Essentials"]));
    }

    [Fact]
    public async Task MoneyOwedToStability_StartsFromTheLedger_AndIncomePutsItBack()
    {
        await using var context = Seed(active: false);
        context.Transactions.AddRange(
            new Transaction
            {
                Id = "fund",
                UserId = TestHelpers.DefaultUserId,
                Date = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc),
                PostedAt = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc),
                Description = "Opening",
                Category = "Adjustment",
                LedgerCategory = "Stability",
                Amount = 2000m,
                AccountId = TestHelpers.AccountIdFor("Stability"),
            },
            new Transaction
            {
                Id = "repair",
                UserId = TestHelpers.DefaultUserId,
                Date = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
                PostedAt = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
                Description = "Repair",
                Category = "Home",
                LedgerCategory = "Stability",
                Amount = -300m,
                AccountId = TestHelpers.AccountIdFor("Stability"),
                StabilityReloadIntent = StabilityReloadIntent.Required,
            });
        await context.SaveChangesAsync();

        var without = (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).Forecast;
        var with = (await NewService(context).ForecastAsync(Scenario(income: 10000m), CancellationToken.None)).Forecast;

        Assert.All(without.Cycles, cycle => Assert.Equal(300m, cycle.StabilityOwed));
        Assert.Null(without.StabilityPutBackOn);
        Assert.Equal(300m, with.Cycles[0].StabilityOwed);
        Assert.Equal(0m, with.Cycles[1].StabilityOwed);
        Assert.Equal(new DateOnly(2026, 11, 28), with.StabilityPutBackOn);
    }

    [Fact]
    public async Task IncomeThisCycle_CountsRecordedPay_AndNothingElse()
    {
        await using var context = Seed(active: false);
        // The seeded 3,000 is an opening balance, not pay.
        Assert.Equal(0m, (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).IncomeThisCycle);

        Transaction Pay(string id, DateTime date) => new()
        {
            Id = id,
            UserId = TestHelpers.DefaultUserId,
            Date = date,
            PostedAt = date,
            Description = "Salary",
            Category = "Salary",
            LedgerCategory = "Income",
            Amount = 5000m,
        };
        context.Transactions.AddRange(
            Pay("this-cycle", new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc)),
            Pay("last-cycle", new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc)));
        await context.SaveChangesAsync();

        Assert.Equal(5000m, (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).IncomeThisCycle);
    }

    private static Transaction Entry(
        string id, DateOnly date, decimal amount, string ledgerCategory, string? accountId,
        string description = "Entry", string category = "Shopping", string? counterAccountId = null) => new()
    {
        Id = id,
        UserId = TestHelpers.DefaultUserId,
        Date = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        PostedAt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        Description = description,
        Category = category,
        LedgerCategory = ledgerCategory,
        Amount = amount,
        AccountId = accountId,
        CounterAccountId = counterAccountId,
    };

    [Fact]
    public async Task EntriesDatedAhead_CountOnTheirOwnDay_NotInTodaysBalance()
    {
        await using var context = Seed(active: false);
        var essentials = TestHelpers.AccountIdFor("Essentials");
        context.Transactions.AddRange(
            Entry("today", Today, -100m, "Essentials", essentials),
            Entry("flight", Today.AddDays(2), -2950m, "Essentials", essentials, "Flight"),
            Entry("refund", new DateOnly(2026, 12, 2), 2950m, "Essentials", essentials, "Refund"),
            // Two accounts of one bucket: nothing changes for the bucket.
            Entry("same-bucket", new DateOnly(2026, 12, 3), 40m, "AccountMove", essentials, counterAccountId: essentials),
            Entry("after-the-forecast", new DateOnly(2027, 6, 1), -500m, "Essentials", essentials));
        await context.SaveChangesAsync();

        var cycles = (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).Forecast.Cycles;

        Assert.Equal(2900m, cycles[0].Opening["Essentials"]);
        var flight = Assert.Single(cycles[0].Lines);
        Assert.Equal((Today.AddDays(2), "Flight", -2950m, ForecastItemKinds.Recorded), (flight.Date, flight.Label, flight.Amount, flight.Kind));
        Assert.Equal(-50m, cycles[0].Closing["Essentials"]);
        // The refund on 2 December used to hide that the flight cannot be paid for.
        Assert.Equal(["Essentials"], cycles[0].ShortBuckets);
        Assert.Equal("Refund", Assert.Single(cycles[1].Lines).Label);
        Assert.Equal(2900m, cycles[2].Closing["Essentials"]);
    }

    [Fact]
    public async Task PayRecordedForTheNextCycle_ReadsAsOneIncome_AndReplacesTheAssumedPay()
    {
        await using var context = Seed(active: false);
        var payday = new DateOnly(2026, 11, 28);
        context.Transactions.Add(Entry("pay", payday, 4000m, "Income", null, "December salary", "Salary"));
        foreach (var (bucket, amount) in new[] { ("Essentials", 2000m), ("Growth", 1000m), ("Stability", 600m), ("Rewards", 400m) })
        {
            context.Transactions.Add(Entry($"pay-split-{bucket}", payday, amount, $"Transfer:Income->{bucket}",
                TestHelpers.AccountIdFor(bucket), $"[Split: {bucket}] December salary", "Transfer"));
        }
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(income: 4000m), CancellationToken.None);

        var cycles = response.Forecast.Cycles;
        Assert.Equal(3000m, cycles[0].Opening.Values.Sum());
        Assert.Equal(4, cycles[1].Lines.Count);
        Assert.All(cycles[1].Lines, line => Assert.Equal(("December salary", ForecastItemKinds.Recorded), (line.Label, line.Kind)));
        Assert.Single(cycles[1].Lines.Select(line => line.IncomeGroup).Distinct());
        Assert.Equal(7000m, cycles[1].Closing.Values.Sum());
        Assert.Equal(11000m, cycles[2].Closing.Values.Sum());
    }

    [Theory]
    // Its own day in every cycle from its first date.
    [InlineData(28, "2026-12-05", "2026-12-05,2027-01-05,2027-02-05")]
    // A first date that has passed carries on from the next one.
    [InlineData(28, "2026-09-25", "2026-11-25,2026-12-25,2027-01-25,2027-02-25")]
    // 28 February already starts the next cycle, so the last one is held to the day before.
    [InlineData(31, "2026-12-30", "2026-12-30,2027-01-30,2027-02-27")]
    public async Task ARepeatingChange_LandsOnceInEveryCycle(int cycleDay, string first, string expected)
    {
        await using var context = Seed(active: false);
        context.FinancialSettings.Single().CycleDay = cycleDay;
        await context.SaveChangesAsync();
        var item = new CashFlowScenarioItem(DateOnly.ParseExact(first, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), -200m, "Rewards", "Golf", EveryCycle: true, Id: "golf");

        var cycles = (await NewService(context).ForecastAsync(Scenario(cycles: 3, items: [item]), CancellationToken.None)).Forecast.Cycles;

        var lines = cycles.SelectMany(cycle => cycle.Lines).ToList();
        Assert.Equal(expected, string.Join(",", lines.Select(line => line.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))));
        Assert.All(lines, line => Assert.Equal(("golf", -200m), (line.SourceId, line.Amount)));
        Assert.All(cycles, cycle => Assert.InRange(cycle.Lines.Count, 0, 1));
    }

    [Fact]
    public async Task WithoutChanges_IsTheSameForecastWithEveryChangeTakenBack()
    {
        await using var context = Seed();
        var service = NewService(context);
        var plain = await service.ForecastAsync(Scenario(income: 4800m), CancellationToken.None);
        var changed = await service.ForecastAsync(
            Scenario(
                income: 4800m,
                items: [new CashFlowScenarioItem(new DateOnly(2026, 12, 10), -1800m, "Essentials", "Tooth crown")],
                skipped: [CashFlowForecastService.BillKey("gym", new DateOnly(2026, 12, 5))]),
            CancellationToken.None);

        Assert.Null(plain.WithoutChanges);
        Assert.NotNull(changed.WithoutChanges);
        Assert.Equal(
            plain.Forecast.Cycles.Select(cycle => cycle.Closing["Essentials"]),
            changed.WithoutChanges.Cycles.Select(cycle => cycle.Closing["Essentials"]));
        // 1,800 spent, 170 not paid.
        Assert.Equal(-1630m, changed.Forecast.Cycles[^1].Closing["Essentials"] - changed.WithoutChanges.Cycles[^1].Closing["Essentials"]);
        // A change outside the forecast changes nothing.
        var later = new CashFlowScenarioItem(new DateOnly(2028, 1, 1), -5m, "Essentials", "Later");
        Assert.Null((await service.ForecastAsync(Scenario(items: [later]), CancellationToken.None)).WithoutChanges);
    }

    [Fact]
    public async Task LastCycle_StatesItsIncomeAndEverydaySpending()
    {
        await using var context = Seed();
        var essentials = TestHelpers.AccountIdFor("Essentials");
        var lastCycle = new DateOnly(2026, 10, 10);
        var bill = Entry("bill", lastCycle, -170m, "Essentials", essentials, category: "Health");
        bill.RecurringPaymentId = "gym";
        context.Transactions.AddRange(
            Entry("pay", new DateOnly(2026, 9, 28), 4700m, "Income", null, "Salary", "Salary"),
            Entry("groceries", lastCycle, -320m, "Essentials", essentials),
            Entry("lunch", new DateOnly(2026, 10, 27), -30m, "Essentials", essentials),
            bill,
            Entry("correction", lastCycle, -99m, "Essentials", essentials, category: "Adjustment"),
            Entry("golf", lastCycle, -250m, "Rewards", TestHelpers.AccountIdFor("Rewards")),
            Entry("this-cycle", new DateOnly(2026, 10, 28), -11m, "Essentials", essentials),
            Entry("cycle-before", new DateOnly(2026, 9, 27), -12m, "Essentials", essentials));
        await context.SaveChangesAsync();

        var response = await NewService(context).ForecastAsync(Scenario(), CancellationToken.None);

        Assert.Equal(new CashFlowLastCycle(4700m, 350m), response.LastCycle);
    }

    /// <summary>
    /// One figure on two pages: what Insights projects for a bucket once its bills are paid, and where
    /// the forecast's current cycle closes.
    /// </summary>
    [Fact]
    public async Task TheEndOfThisCycle_IsWhatInsightsProjects()
    {
        await using var context = Seed();
        var essentials = TestHelpers.AccountIdFor("Essentials");
        var october = new DateOnly(2026, 10, 5);
        context.RecurringPayments.Single().StartDate = "2026-10-05";
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-oct",
            UserId = TestHelpers.DefaultUserId,
            RecurringPaymentId = "gym",
            OccurrenceDate = october,
            Name = "Gym",
            Category = "Health",
            LedgerCategory = "Essentials",
            ScheduledAmount = 200m,
            Status = RecurringOccurrenceStatus.PartiallyPaid,
        });
        var partial = Entry("partial", october, -50m, "Essentials", essentials, category: "Health");
        partial.RecurringPaymentId = "gym";
        partial.RecurringOccurrenceDate = october;
        context.Transactions.AddRange(
            partial,
            Entry("groceries", new DateOnly(2026, 11, 20), -320m, "Essentials", essentials),
            // Dated after today, still inside this cycle.
            Entry("refund", new DateOnly(2026, 11, 26), 400m, "Essentials", essentials));
        await context.SaveChangesAsync();
        var occurrences = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        var insights = System.Text.Json.JsonSerializer.SerializeToElement(await new FinancialService(
                context,
                new CycleBalanceService(context),
                new RecurringPaymentAlertService(context, occurrences, Clock()),
                occurrences,
                Clock())
            .GetDashboardDataAsync("Oct", 2026, persistSelection: false));

        var current = (await NewService(context).ForecastAsync(Scenario(), CancellationToken.None)).Forecast.Cycles[0];

        var balance = ObfuscationHelper.Deobfuscate(insights.GetProperty("categories")[0].GetProperty("remaining").GetString()!);
        // This cycle's 170 on the 5th, and the 150 October still owes.
        var bills = ObfuscationHelper.Deobfuscate(insights.GetProperty("stabilityRecovery").GetProperty("EssentialsCommitted").GetString()!);
        Assert.Equal((3030m, 320m), (balance, bills));
        Assert.Equal(balance - 400m, current.Opening["Essentials"]);
        Assert.Equal(balance - bills, current.Closing["Essentials"]);
    }

    [Fact]
    public void Validate_RejectsAnOverlongItemId()
    {
        CashFlowScenario With(int length) => Scenario(items:
            [new CashFlowScenarioItem(Today, -1m, "Essentials", "Lunch", Id: new string('a', length))]);

        Assert.Null(CashFlowForecastService.Validate(With(CashFlowForecastService.MaxItemIdLength)));
        Assert.NotNull(CashFlowForecastService.Validate(With(CashFlowForecastService.MaxItemIdLength + 1)));
    }
}
