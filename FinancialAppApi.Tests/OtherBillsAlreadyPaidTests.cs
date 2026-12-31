using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>
/// Working out one bill's dates reads the payments already in the ledger. Payments of other bills are
/// in it too, and have their own dates already.
/// </summary>
public sealed class OtherBillsAlreadyPaidTests
{
    private static readonly DateOnly Today = new(2026, 8, 10);
    private static readonly DateOnly PaidOn = new(2026, 8, 5);

    [Fact]
    public async Task ABillCanBeEditedPausedAndDeleted()
    {
        await using var context = await WithPaidBillAsync();
        var service = new RecurringPaymentService(context, clock: Clock());

        var rent = await context.RecurringPayments.AsNoTracking().SingleAsync(bill => bill.Id == "rent");
        rent.Amount = -1200m;
        Assert.Equal(UpdateRecurringPaymentStatus.Updated, (await service.UpdateRecurringPaymentAsync("rent", rent)).Status);

        context.ChangeTracker.Clear();
        service = new RecurringPaymentService(context, clock: Clock());
        Assert.Equal(ToggleRecurringPaymentStatus.Updated, (await service.ToggleActiveAsync("rent", false)).Status);

        context.ChangeTracker.Clear();
        service = new RecurringPaymentService(context, clock: Clock());
        Assert.Equal(DeleteRecurringPaymentStatus.Deleted, (await service.DeleteRecurringPaymentAsync("rent")).Status);

        await AssertPaidOnceAsync(context);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABillComingDueIsReadWhileAPausedOrDeletedOneWasPaid(bool deleted)
    {
        await using var context = await WithPaidBillAsync();
        var internet = await context.RecurringPayments.SingleAsync(bill => bill.Id == "internet");
        internet.Active = false;
        if (deleted) context.RecurringPayments.Remove(internet);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var due = await Ledger(context).GetPendingDueAsync(await context.RecurringPayments.ToListAsync());

        Assert.Equal(new DateOnly(2026, 8, 7), Assert.Single(due).OccurrenceDate);
        await AssertPaidOnceAsync(context);
    }

    private static async Task AssertPaidOnceAsync(AppDbContext context)
    {
        context.ChangeTracker.Clear();
        var paid = await context.RecurringPaymentOccurrences.SingleAsync(row => row.RecurringPaymentId == "internet");
        Assert.Equal((PaidOn, RecurringOccurrenceStatus.Paid, false), (paid.OccurrenceDate, paid.Status, paid.Reconstructed));
    }

    private static async Task<AppDbContext> WithPaidBillAsync()
    {
        const string userId = "test-user";
        var context = TestHelpers.NewInMemoryContext();
        context.SetCurrentUser(userId);
        context.FinancialSettings.Add(new FinancialSetting { UserId = userId, CycleDay = 25 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills", UserId = userId, Name = "Bills" });
        context.LedgerAccounts.Add(
            new LedgerAccount { Id = "acc-main", UserId = userId, Name = "Maybank", Bucket = "Essentials", Kind = "Bank" });
        context.RecurringPayments.AddRange(Bill("internet", 5), Bill("rent", 7));
        context.RecurringPaymentOccurrences.Add(new RecurringPaymentOccurrence
        {
            Id = "occ-internet-20260805", UserId = userId, RecurringPaymentId = "internet", OccurrenceDate = PaidOn,
            Name = "internet", ScheduledAmount = 100m, Status = RecurringOccurrenceStatus.Paid, PaidDate = PaidOn,
        });
        context.Transactions.Add(new Transaction
        {
            Id = "pay-1", UserId = userId, Date = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc), Description = "internet", Amount = -100m,
            Category = "Bills", LedgerCategory = "Essentials", AccountId = "acc-main",
            RecurringPaymentId = "internet", RecurringOccurrenceDate = PaidOn,
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return context;

        static RecurringPayment Bill(string id, int day) => new()
        {
            Id = id, UserId = userId, Name = id, Amount = -100m, Frequency = "Monthly", Category = "Bills",
            LedgerCategory = "Essentials", AccountId = "acc-main", DueDate = day, StartDate = $"2026-01-{day:00}",
            Active = true, PaymentMode = RecurringPaymentMode.Manual, OccurrenceTrackingStartDate = new DateOnly(2026, 8, 1),
        };
    }

    private static RecurringOccurrenceLedgerService Ledger(AppDbContext context) =>
        new(context, new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance), Clock());

    private static FinancialClock Clock() => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTime(new(Today, new TimeOnly(4, 0), TimeSpan.Zero)));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
