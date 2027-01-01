using System.Data.Common;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Investments;
using FinancialAppApi.Services.Loans;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public sealed class PerformanceQueryCountTests
{
    [Fact]
    public async Task HistoricalAccountSnapshot_UsesBoundedReplaysForBothBalanceDates()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var accountId = TestHelpers.AccountIdFor("Essentials");
        var movements = new (DateOnly Date, decimal Amount)[]
        {
            (new DateOnly(2021, 11, 20), 100m),
            (new DateOnly(2021, 12, 20), -10m),
            (new DateOnly(2022, 1, 15), -20m),
            (new DateOnly(2026, 3, 20), 30m),
        };
        fixture.Context.Transactions.AddRange(movements.Select(movement => new Transaction
        {
            Id = $"movement-{movement.Date:yyyy-MM-dd}", Date = TransactionDate.StartOfDate(movement.Date),
            Description = "Movement", Category = "Other", LedgerCategory = "Essentials",
            AccountId = accountId, Amount = movement.Amount,
        }));
        await fixture.Context.SaveChangesAsync();
        await new CycleBalanceService(fixture.Context).EnsureComputedThroughAsync(2026, 2, 15);
        var account = await fixture.Context.LedgerAccounts.SingleAsync(item => item.Id == accountId);
        fixture.Counter.Reset();

        var clock = new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(2026, 3, 23, 0, 0, 0, TimeSpan.Zero)));
        var snapshot = await new LedgerAccountBalanceService(fixture.Context, clock: clock)
            .GetBalanceSnapshotAsync([account], TransactionDate.StartOfDate(new DateOnly(2022, 1, 15)), cycleDay: 15);

        Assert.Equal(90m, snapshot.ThroughExclusive[accountId]);
        Assert.Equal(100m, snapshot.Current[accountId]);
        var ledgerReads = fixture.Counter.Commands.Where(sql => sql.Contains("FROM \"Transactions\"")).ToList();
        Assert.Equal(2, ledgerReads.Count);
        Assert.All(ledgerReads, sql => Assert.Contains("\"Date\" >=", sql));
        Assert.Single(ledgerReads, sql => sql.Contains("\"Date\" <"));
    }

    [Fact]
    public async Task OrdinaryTransactionPage_SkipsFullHistoryStabilityReplay()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        fixture.Context.Transactions.Add(new Transaction
        {
            Id = "ordinary-page-row",
            Date = TransactionDate.StartOfDate(new DateOnly(2026, 7, 10)),
            PostedAt = DateTime.UtcNow,
            Description = "Coffee",
            Category = "Food",
            LedgerCategory = "Rewards",
            Amount = -5m,
            AccountId = "acct-rewards",
        });
        await fixture.Context.SaveChangesAsync();
        fixture.Counter.Reset();

        var result = await new TransactionQueryService(fixture.Context).GetTransactionsAsync(
            all: true, page: 1, pageSize: 10);

        Assert.Single(result.Items);
        Assert.Equal(2, fixture.Counter.CommandCount);
    }

    // Settings, active payments, cycle transactions, occurrence ledger, accounts, the cached
    // per-cycle account snapshot, and the account-attribution rows after that snapshot -- seven
    // reads, each of a distinct shared input, and no repeats. The ledger's backfill deliberately
    // reuses the transactions already loaded here rather than scanning them a second time.
    //
    // The snapshot lookup is the seventh read and it is the point: it is a single-row primary-key
    // hit that replaces what used to be an unbounded scan of the entire Transactions table, so the
    // query count rises by one while the rows read stop growing with the age of the account.
    [Fact]
    public async Task BootstrapSnapshot_LoadsSharedCoreDataInSevenQueries()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        fixture.Context.FinancialSettings.Add(new FinancialSetting
        {
            UserId = TestHelpers.DefaultUserId,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            CycleDay = 1
        });
        await fixture.Context.SaveChangesAsync();
        fixture.Counter.Reset();

        var occurrenceService = new RecurringOccurrenceService(
            NullLogger<RecurringOccurrenceService>.Instance);
        var financialService = new FinancialService(
            fixture.Context,
            new CycleBalanceService(fixture.Context),
            new RecurringPaymentAlertService(
                fixture.Context,
                occurrenceService),
            occurrenceService);

        _ = await financialService.CreateBootstrapSnapshotAsync(
            "Jul",
            2026,
            persistSelection: false,
            CancellationToken.None);

        Assert.Equal(7, fixture.Counter.CommandCount);
    }

    // The cycle recap compares against one earlier cycle. It used to build that cycle's whole
    // dashboard for it: accounts, balances, bills, guides and plan, all thrown away.
    [Fact]
    public async Task CycleComparison_ReadsTheSettingsAndThatCyclesTransactionsOnly()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        fixture.Context.FinancialSettings.Add(new FinancialSetting
        {
            UserId = TestHelpers.DefaultUserId,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            CycleDay = 1
        });
        await fixture.Context.SaveChangesAsync();
        fixture.Counter.Reset();

        var occurrenceService = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        _ = await new FinancialService(
                fixture.Context,
                new CycleBalanceService(fixture.Context),
                new RecurringPaymentAlertService(fixture.Context, occurrenceService),
                occurrenceService)
            .GetCycleComparisonAsync("Jun", 2026);

        Assert.Equal(2, fixture.Counter.CommandCount);
    }

    // The full dashboard reuses the snapshot's settings and active recurring payments when it
    // builds the pending-bill alerts. The alert service used to re-read both itself, which cost
    // /api/bootstrap two extra round trips on every cold start and every post-drain refresh.
    [Fact]
    public async Task DashboardData_ReusesSnapshotDataForPendingBillAlerts()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        fixture.Context.FinancialSettings.Add(new FinancialSetting
        {
            UserId = TestHelpers.DefaultUserId,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            CycleDay = 1
        });
        fixture.Context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "rp-1",
            UserId = TestHelpers.DefaultUserId,
            Name = "Streaming",
            Amount = 15m,
            Category = "Entertainment",
            LedgerCategory = "Rewards",
            AccountId = TestHelpers.AccountIdFor("Rewards"),
            Frequency = "Monthly",
            StartDate = "2026-01-05",
            PaymentMode = RecurringPaymentMode.Manual,
            Active = true
        });
        await fixture.Context.SaveChangesAsync();

        var occurrenceService = new RecurringOccurrenceService(
            NullLogger<RecurringOccurrenceService>.Instance);
        var financialService = new FinancialService(
            fixture.Context,
            new CycleBalanceService(fixture.Context),
            new RecurringPaymentAlertService(fixture.Context, occurrenceService),
            occurrenceService);

        var snapshot = await financialService.CreateBootstrapSnapshotAsync(
            "Jul",
            2026,
            persistSelection: false,
            CancellationToken.None);
        // Warm-up. The very first read of a bill also *materialises* its occurrence rows back
        // to the tracking start, which is a one-time write, not a per-request cost. The guard
        // below is about the steady-state round trips every later request pays.
        await new RecurringPaymentAlertService(fixture.Context, occurrenceService)
            .GetSubscriptionAlertsAsync(CancellationToken.None);

        // Standalone: settings + active payments + occurrence ledger.
        fixture.Counter.Reset();
        var standaloneAlerts = await new RecurringPaymentAlertService(fixture.Context, occurrenceService)
            .GetSubscriptionAlertsAsync(CancellationToken.None);
        Assert.Equal(3, fixture.Counter.CommandCount);

        // Dashboard path: settings and payments come from the snapshot, so only the ledger is
        // read. One query covers the whole range -- materialising a range must never cost a
        // lookup per occurrence date.
        fixture.Counter.Reset();
        var snapshotAlerts = await new RecurringPaymentAlertService(fixture.Context, occurrenceService)
            .GetSubscriptionAlertsAsync(
                snapshot.Cycle.CycleDay,
                snapshot.ActiveRecurringPayments,
                CancellationToken.None);
        Assert.Equal(1, fixture.Counter.CommandCount);

        // Fewer queries, same answer -- the point of the overload is the round trips, not a
        // different result.
        Assert.Equal(standaloneAlerts.Count, snapshotAlerts.Count);
        Assert.NotEmpty(snapshotAlerts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task RecurringList_NextOccurrenceQueryCountIsConstant(int paymentCount)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var today = new DateOnly(2026, 7, 10);
        for (var index = 0; index < paymentCount; index++)
        {
            var id = $"rp-{index}";
            fixture.Context.RecurringPayments.Add(new RecurringPayment
            {
                Id = id,
                UserId = TestHelpers.DefaultUserId,
                Name = $"Payment {index}",
                Amount = 10m,
                Category = "Bills",
                LedgerCategory = "Essentials",
                AccountId = TestHelpers.AccountIdFor("Essentials"),
                Frequency = "Monthly",
                StartDate = "2026-01-01",
                DueDate = 15,
                PaymentMode = RecurringPaymentMode.Manual,
                OccurrenceTrackingStartDate = today,
                Active = true
            });
            fixture.Context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
            {
                Id = $"occ-{id}-20260715",
                UserId = TestHelpers.DefaultUserId,
                RecurringPaymentId = id,
                OccurrenceDate = new DateOnly(2026, 7, 15),
                Name = $"Payment {index}",
                ScheduledAmount = 10m,
                Category = "Bills",
                LedgerCategory = "Essentials",
                PaymentMode = RecurringPaymentMode.Manual,
                Status = RecurringOccurrenceStatus.Pending
            });
        }
        await fixture.Context.SaveChangesAsync();
        fixture.Context.ChangeTracker.Clear();
        fixture.Counter.Reset();

        var clock = new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(2026, 7, 10, 0, 0, 0, TimeSpan.Zero)));
        var occurrenceDates = new RecurringOccurrenceService(
            NullLogger<RecurringOccurrenceService>.Instance);
        var projections = await new RecurringPaymentService(fixture.Context)
            .GetRecurringPaymentsAsync();
        var service = new RecurringPaymentPayEarlyService(
            fixture.Context,
            occurrenceDates,
            new CycleBalanceService(fixture.Context),
            clock);

        var result = await service.GetNextUnpaidOccurrencesAsync(projections);

        Assert.Equal(paymentCount, result.Count);
        Assert.Equal(2, fixture.Counter.CommandCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task RecurringList_LinkMetadataUsesOneQueryAtAnyListSize(int paymentCount)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        for (var index = 0; index < paymentCount; index++)
        {
            var id = $"bill-{index}";
            fixture.Context.RecurringPayments.Add(new RecurringPayment
            {
                Id = id,
                Name = $"Bill {index}",
                Amount = -100m,
                Frequency = "Monthly",
                Category = "Bills",
                LedgerCategory = "Essentials",
                AccountId = TestHelpers.AccountIdFor("Essentials"),
                DueDate = 1,
                StartDate = "2026-01-01",
                Active = true
            });
            fixture.Context.Loans.Add(new Loan
            {
                Id = $"loan-{index}",
                Name = $"Loan {index}",
                RecurringPaymentId = id,
                OpeningPrincipal = 1000m,
                TrackingStartDate = new DateOnly(2026, 1, 1),
                AnnualRatePercent = 5m,
                TermPeriods = 12,
                InterestMethod = LoanInterestMethod.ReducingBalance,
                ScheduleFrequency = "Monthly",
                ScheduleDueDay = 1,
                ScheduleStartDate = new DateOnly(2026, 1, 1),
                ScheduleStatus = LoanScheduleStatus.Complete
            });
        }
        await fixture.Context.SaveChangesAsync();
        fixture.Context.ChangeTracker.Clear();
        fixture.Counter.Reset();

        var rows = await new RecurringPaymentService(fixture.Context).GetRecurringPaymentsAsync();

        Assert.Equal(paymentCount, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row.LinkedLoanId));
        Assert.Equal(1, fixture.Counter.CommandCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task LoanList_ReplayUsesFiveQueriesAtAnyListSize(int loanCount)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        for (var index = 0; index < loanCount; index++)
        {
            var billId = $"bill-{index}";
            fixture.Context.RecurringPayments.Add(new RecurringPayment
            {
                Id = billId,
                Name = $"Bill {index}",
                Amount = -100m,
                Frequency = "Monthly",
                Category = "Bills",
                LedgerCategory = "Essentials",
                AccountId = TestHelpers.AccountIdFor("Essentials"),
                DueDate = 1,
                StartDate = "2026-01-01",
                Active = true
            });
            fixture.Context.Loans.Add(new Loan
            {
                Id = $"loan-{index}",
                Name = $"Loan {index}",
                RecurringPaymentId = billId,
                OpeningPrincipal = 1000m,
                TrackingStartDate = new DateOnly(2026, 1, 1),
                AnnualRatePercent = 5m,
                TermPeriods = 12,
                InterestMethod = LoanInterestMethod.ReducingBalance,
                ScheduleFrequency = "Monthly",
                ScheduleDueDay = 1,
                ScheduleStartDate = new DateOnly(2026, 1, 1),
                ScheduleStatus = LoanScheduleStatus.Complete
            });
        }
        await fixture.Context.SaveChangesAsync();
        fixture.Context.ChangeTracker.Clear();
        fixture.Counter.Reset();

        var rows = await new LoanService(fixture.Context).GetLoansAsync();

        Assert.Equal(loanCount, rows.Count);
        Assert.All(rows, row => Assert.True(row.Replay.FutureSchedule.Count <= 6));
        // Loans, their bills, their tagged transactions, and the standing full-settlement rows. The
        // settlement read used to be skipped whenever every linked bill was active, but that flag is
        // the user's pause switch and says nothing about whether a payoff stands — so a resumed bill
        // silently un-settled its loan. It is a constant, indexed read bounded by the number of
        // loans, not by the age of the account, which is the cost rule that matters here. The fifth
        // reads each occurrence's scheduled amount, the figure the bill settles against, so the loan
        // agrees with its bill about which instalments are paid.
        Assert.Equal(5, fixture.Counter.CommandCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task InvestmentTransactionValidation_ReusesTwoQuerySnapshotAtAnyHistorySize(
        int historySize)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var accountId = Guid.NewGuid();
        fixture.Context.InvestmentAccounts.Add(new InvestmentAccount
        {
            Id = accountId,
            UserId = TestHelpers.DefaultUserId,
            Name = "Query-count account",
            BaseCurrency = "USD"
        });
        for (var index = 0; index < historySize; index++)
        {
            fixture.Context.InvestmentCashFlows.Add(new InvestmentCashFlow
            {
                Id = Guid.NewGuid(),
                UserId = TestHelpers.DefaultUserId,
                AccountId = accountId,
                Type = "Deposit",
                Date = new DateOnly(2020, 1, 1).AddDays(index),
                Currency = "USD",
                Amount = 100m,
                CreatedAt = DateTime.UtcNow.AddSeconds(index),
                UpdatedAt = DateTime.UtcNow.AddSeconds(index)
            });
        }
        await fixture.Context.SaveChangesAsync();

        fixture.Context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            Id = Guid.NewGuid(),
            UserId = TestHelpers.DefaultUserId,
            AccountId = accountId,
            Type = "Withdrawal",
            Date = new DateOnly(2026, 7, 2),
            Currency = "USD",
            Amount = -10m,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        fixture.Counter.Reset();

        var service = new InvestmentHistoryValidationService(
            fixture.Context,
            new InvestmentAccountingService());

        var result = await service.ValidateTransactionMutationAsync(CancellationToken.None);

        Assert.Null(result.PositionError);
        Assert.Null(result.CashError);
        Assert.Equal(2, fixture.Counter.CommandCount);
    }

    // Constant-currency reporting reads only today's rate, so the read is one query returning one
    // bar per pair however many years of rates are stored.
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task InvestmentTodaysRates_ReadOneBarPerPairInOneQueryAtAnyHistorySize(int days)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var today = new DateOnly(2031, 6, 30);
        for (var offset = 0; offset < days; offset++)
        {
            var date = today.AddDays(-offset);
            fixture.Context.FxRateBars.AddRange(
                new FxRateBar { Provider = "test", BaseCurrency = "USD", QuoteCurrency = "MYR", MarketDate = date, Rate = 4m + offset },
                new FxRateBar { Provider = "test", BaseCurrency = "USD", QuoteCurrency = "SGD", MarketDate = date, Rate = 1m + offset },
                new FxRateBar { Provider = "other", BaseCurrency = "USD", QuoteCurrency = "MYR", MarketDate = date, Rate = 99m });
        }
        // A bar dated after "today" is never today's rate, and a pair last priced before the
        // lookback has no current rate at all.
        fixture.Context.FxRateBars.AddRange(
            new FxRateBar { Provider = "test", BaseCurrency = "USD", QuoteCurrency = "MYR", MarketDate = today.AddDays(1), Rate = 7m },
            new FxRateBar
            {
                Provider = "test", BaseCurrency = "MYR", QuoteCurrency = "JPY",
                MarketDate = today.AddDays(-InvestmentConstantCurrency.RateLookbackDays - 1), Rate = 33m,
            });
        await fixture.Context.SaveChangesAsync();
        fixture.Counter.Reset();

        var bars = await InvestmentConstantCurrency.LatestFxBarsAsync(
            fixture.Context, "test", ["MYR"], today, CancellationToken.None);

        Assert.Equal(1, fixture.Counter.CommandCount);
        Assert.Equal(
            [("USD", "MYR", today, 4m), ("USD", "SGD", today, 1m)],
            bars.Select(bar => (bar.BaseCurrency, bar.QuoteCurrency, bar.MarketDate, bar.Rate))
                .OrderBy(bar => bar.QuoteCurrency).ToList());
    }

    [Fact]
    public async Task BulkCreate_ReadsAsOftenForFortyEntriesAsForTwo()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        fixture.Context.FinancialSettings.Add(new FinancialSetting
        {
            UserId = TestHelpers.DefaultUserId,
            SelectedMonth = "Jul",
            SelectedYear = 2026,
            CycleDay = 1
        });
        fixture.Context.TransactionCategories.Add(new TransactionCategory { Id = "cat-food", Name = "Food" });
        await fixture.Context.SaveChangesAsync();

        async Task<int> ReadsForAsync(string prefix, int entryCount)
        {
            fixture.Context.ChangeTracker.Clear();
            fixture.Counter.Reset();
            var cycles = new CycleBalanceService(fixture.Context);
            var service = new TransactionPersistenceService(
                fixture.Context,
                cycles,
                new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance),
                new Services.Stability.StabilityRecoveryService(fixture.Context, cycles));
            var requests = Enumerable.Range(0, entryCount)
                .Select(index => new TransactionMutationRequest(
                    $"{prefix}-{index}", "2026-07-10", null, "Lunch", "Food", "Essentials",
                    ObfuscationHelper.Obfuscate(-5m), null, null, AccountId: TestHelpers.AccountIdFor("Essentials")))
                .ToList();

            var result = await service.CreateTransactionsAsync(requests);

            Assert.Equal(TransactionMutationStatus.Created, result.Status);
            Assert.Equal(entryCount, result.Transactions.Count);
            return fixture.Counter.Commands.Count(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));
        }

        var readsForTwo = await ReadsForAsync("two", 2);
        var readsForForty = await ReadsForAsync("forty", 40);

        // Recorded ids, categories, accounts, detached documents and the settings.
        Assert.Equal(5, readsForTwo);
        Assert.Equal(readsForTwo, readsForForty);
    }

    private sealed class SqliteFixture : IAsyncDisposable
    {
        private SqliteFixture(
            SqliteConnection connection,
            AppDbContext context,
            CountingCommandInterceptor counter)
        {
            Connection = connection;
            Context = context;
            Counter = counter;
        }

        public SqliteConnection Connection { get; }
        public AppDbContext Context { get; }
        public CountingCommandInterceptor Counter { get; }

        public static async Task<SqliteFixture> CreateAsync()
        {
            var connection = TestHelpers.NewSqliteConnection();
            var counter = new CountingCommandInterceptor();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(counter)
                .Options;
            var context = new AppDbContext(options);
            context.SetCurrentUser(TestHelpers.DefaultUserId);
            context.AppUsers.Add(new AppUser
            {
                Id = TestHelpers.DefaultUserId,
                Username = "query-count-user",
                NormalizedUsername = "QUERY-COUNT-USER",
                PasswordHash = "not-used"
            });
            // Placement is explicit and (UserId, AccountId) is a real foreign key under SQLite, so
            // every bucket needs an account before anything can reference one. Seeded before the
            // counter resets so it never shows up in a measured query count.
            TestHelpers.SeedLedgerAccounts(context);
            await context.SaveChangesAsync();
            counter.Reset();
            return new SqliteFixture(connection, context, counter);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private sealed class CountingCommandInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public int CommandCount => Commands.Count;

        public void Reset() => Commands.Clear();

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Commands.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
