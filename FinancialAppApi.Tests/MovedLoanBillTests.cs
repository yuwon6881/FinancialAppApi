using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Loans;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>
/// A loan of five payments, on the 5th from July to November, whose bill moves to the 20th once July and
/// August are paid. The loan keeps its own dates, and the bill still asks for each payment once.
/// </summary>
public sealed class MovedLoanBillTests
{
    private static readonly DateOnly Today = new(2026, 8, 10);
    private static readonly DateOnly Later = new(2027, 1, 31);

    [Fact]
    public async Task TheMonthItMoves_IsNotAskedForTwice_AndTheLastPaymentIsKept()
    {
        await using var context = await SeededAsync();

        await MoveAsync(context, "2026-07-20", end: "2026-11-05");

        var bill = await context.RecurringPayments.AsNoTracking().SingleAsync();
        Assert.Equal("2026-11-20", bill.EndDate);
        Assert.Equal(5, (await context.Loans.AsNoTracking().SingleAsync()).TermPeriods);
        Assert.Equal(["2026-09-20", "2026-10-20", "2026-11-20"], await AskedAsync(context));

        // Renaming it leaves the end alone, and moving it back takes the loan's own end again.
        await MoveAsync(context, "2026-07-20", end: "2026-11-20", name: "Car");
        Assert.Equal("2026-11-20", (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
        await MoveAsync(context, "2026-07-05", end: "2026-11-20");
        Assert.Equal("2026-11-05", (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
        Assert.Equal(["2026-09-05", "2026-10-05", "2026-11-05"], await AskedAsync(context));
    }

    [Theory]
    [InlineData("2026-10-10", "2026-10-20", 4)]
    [InlineData("2026-10-31", "2026-10-31", 4)]
    [InlineData("2026-12-05", "2026-12-20", 6)]
    public async Task AnEndChosenWithTheMove_ReachesTheLastPaymentItCounts(string chosen, string kept, int payments)
    {
        await using var context = await SeededAsync();

        await MoveAsync(context, "2026-07-20", end: chosen);

        Assert.Equal(kept, (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
        Assert.Equal(payments, (await context.Loans.AsNoTracking().SingleAsync()).TermPeriods);
        Assert.Equal(payments - 2, (await AskedAsync(context)).Length);
    }

    [Fact]
    public async Task APaymentStillToCome_IsNotLostWhenItsNewDayHasPassed()
    {
        await using var context = await SeededAsync();
        context.Transactions.Remove(await context.Transactions.SingleAsync(paid => paid.Id == "paid-08"));
        await context.SaveChangesAsync();

        await MoveAsync(context, "2026-07-02", end: "2026-11-05", today: new(2026, 8, 4));

        // July is paid, so four of the five are left.
        Assert.Equal(["2026-08-05", "2026-09-02", "2026-10-02", "2026-11-02"], await AskedAsync(context));
        Assert.Equal(5, (await context.Loans.AsNoTracking().SingleAsync()).TermPeriods);
    }

    [Fact]
    public async Task ChangingOrRemovingTheLoan_KeepsTheBillsOwnDay()
    {
        await using var context = await SeededAsync();
        await MoveAsync(context, "2026-07-20", end: "2026-11-05");
        var service = new LoanService(context, new RecurringOccurrenceLedgerService(context, Dates(), Clock(Today)));

        var longer = await context.Loans.AsNoTracking().SingleAsync();
        longer.TermPeriods = 6;
        Assert.Equal(LoanMutationStatus.Success, (await service.UpdateLoanAsync(longer.Id, longer)).Status);
        Assert.Equal("2026-12-20", (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
        Assert.Equal(["2026-09-20", "2026-10-20", "2026-11-20", "2026-12-20"], await AskedAsync(context));

        await service.DeleteLoanAsync(longer.Id, reopenBill: true);
        Assert.Null((await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
        Assert.Equal("2026-09-20", (await AskedAsync(context))[0]);
    }

    [Fact]
    public async Task PayingAheadOnTheLoansPage_AnswersForTheBillsMonthUntilItIsUndone()
    {
        await using var context = await SeededAsync();
        await MoveAsync(context, "2026-07-20", end: "2026-11-05");
        var paid = await Repayments(context).AdvanceCyclesRepaymentAsync("loan-1", 1, "acc-main", "ahead");
        Assert.True(paid.Status == LoanRepaymentStatus.Success, paid.Message);
        Assert.Equal(["2026-10-20", "2026-11-20"], await AskedAsync(context));

        Assert.Equal(LoanRepaymentStatus.Success, (await Repayments(context).UndoRepaymentActionAsync(paid.ActionId!)).Status);
        Assert.Equal(["2026-09-20", "2026-10-20", "2026-11-20"], await AskedAsync(context));
    }

    private static LoanRepaymentService Repayments(AppDbContext context)
    {
        var balances = new CycleBalanceService(context);
        var ledger = new RecurringOccurrenceLedgerService(context, Dates(), Clock(Today));
        return new LoanRepaymentService(context, new LoanService(context, ledger),
            new TransactionPersistenceService(context, balances, Dates(),
                new Services.Stability.StabilityRecoveryService(context, balances, Clock(Today)), ledger, Clock(Today)),
            Clock(Today));
    }

    private static async Task MoveAsync(AppDbContext context, string start, string end, string? name = null, DateOnly? today = null)
    {
        context.ChangeTracker.Clear();
        var bill = await context.RecurringPayments.AsNoTracking().SingleAsync();
        (bill.StartDate, bill.DueDate, bill.EndDate, bill.Name) = (start, DateOnly.Parse(start).Day, end, name ?? bill.Name);
        var saved = await new RecurringPaymentService(context, clock: Clock(today ?? Today)).UpdateRecurringPaymentAsync(bill.Id, bill);
        Assert.Equal(UpdateRecurringPaymentStatus.Updated, saved.Status);
        context.ChangeTracker.Clear();
    }

    /// <summary>Every date asked for by the end of January. What that adds is taken out again.</summary>
    private static async Task<string[]> AskedAsync(AppDbContext context)
    {
        context.ChangeTracker.Clear();
        var before = await context.RecurringPaymentOccurrences.AsNoTracking().Select(row => row.Id).ToListAsync();
        var due = await new RecurringOccurrenceLedgerService(context, Dates(), Clock(Later))
            .GetPendingDueAsync(await context.RecurringPayments.ToListAsync());
        context.ChangeTracker.Clear();
        context.RemoveRange(await context.RecurringPaymentOccurrences.Where(row => !before.Contains(row.Id)).ToListAsync());
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return due.Select(row => row.OccurrenceDate.ToString("yyyy-MM-dd")).ToArray();
    }

    private static async Task<AppDbContext> SeededAsync()
    {
        const string userId = "test-user";
        var context = TestHelpers.NewInMemoryContext();
        context.SetCurrentUser(userId);
        context.FinancialSettings.Add(new FinancialSetting { UserId = userId, CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-car", UserId = userId, Name = "Transport" });
        context.LedgerAccounts.Add(
            new LedgerAccount { Id = "acc-main", UserId = userId, Name = "Maybank", Bucket = "Essentials", Kind = "Bank" });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "bill-1", UserId = userId, Name = "Car loan", Amount = -100m, Frequency = "Monthly", Category = "Transport",
            LedgerCategory = "Essentials", AccountId = "acc-main", StartDate = "2026-07-05", DueDate = 5, EndDate = "2026-11-05",
            PaymentMode = RecurringPaymentMode.Manual, OccurrenceTrackingStartDate = new DateOnly(2026, 7, 5), Active = true
        });
        context.Loans.Add(new Loan
        {
            Id = "loan-1", UserId = userId, Name = "Car loan", RecurringPaymentId = "bill-1", OpeningPrincipal = 1000m,
            TrackingStartDate = new DateOnly(2026, 7, 5), TermPeriods = 5, InterestMethod = LoanInterestMethod.ReducingBalance,
            ScheduleStatus = LoanScheduleStatus.Complete, ScheduleFrequency = "Monthly", ScheduleDueDay = 5,
            ScheduleStartDate = new DateOnly(2026, 7, 5)
        });
        foreach (var date in new[] { new DateOnly(2026, 7, 5), new DateOnly(2026, 8, 5) })
        {
            context.Transactions.Add(new Transaction
            {
                Id = $"paid-{date:MM}", UserId = userId, Date = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                PostedAt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), Description = "Car loan", Category = "Transport",
                LedgerCategory = "Essentials", AccountId = "acc-main", Amount = -200m,
                RecurringPaymentId = "bill-1", RecurringOccurrenceDate = date
            });
        }
        await context.SaveChangesAsync();
        return context;
    }

    private static RecurringOccurrenceService Dates() => new(NullLogger<RecurringOccurrenceService>.Instance);

    private static FinancialClock Clock(DateOnly day) => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTimeProvider(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)));

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }
}
