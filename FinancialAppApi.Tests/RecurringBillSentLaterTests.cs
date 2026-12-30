using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>
/// A bill added, changed, paused or deleted with no connection, and sent only after one of its due
/// dates. It counts from the day it was made, not from the day it arrived.
/// </summary>
public sealed class RecurringBillSentLaterTests
{
    private static readonly DateOnly Today = new(2026, 8, 5);
    private static readonly DateOnly Due = new(2026, 8, 3);
    private const string Made = "2026-08-01";

    [Fact]
    public async Task ABillAddedBeforeItsFirstDueDate_IsStillAskedFor()
    {
        await using var context = await SeededAsync(withBill: false);
        await NewController(context).PostRecurringPayment(Bill(madeOn: Made));

        var due = Assert.Single(await DueAsync(context));
        Assert.Equal(Due, due.OccurrenceDate);
    }

    [Fact]
    public async Task ABillAddedAndPaidBeforeEitherIsSent_KeepsThePayment()
    {
        await using var context = await SeededAsync(withBill: false);
        await NewController(context).PostRecurringPayment(Bill(madeOn: Made));

        var result = await NewSettlement(context).SettleAsync(
            "bill-1", Due, RecurringOccurrenceStatus.Paid, Due, "pay", accountId: "acc-main");

        Assert.Equal(RecurringSettlementStatus.Success, result.Status);
        Assert.Empty(await DueAsync(context));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-08-05")]
    [InlineData("2027-01-01")]
    [InlineData("2019-01-01")]
    [InlineData("yesterday")]
    public async Task ABillWithNoBelievableDay_CountsFromToday(string? madeOn)
    {
        await using var context = await SeededAsync(withBill: false);
        await NewController(context).PostRecurringPayment(Bill(madeOn: madeOn));

        Assert.Empty(await DueAsync(context));
    }

    [Fact]
    public async Task AnAmountChangedBeforeTheDueDate_IsWhatFallsDue()
    {
        await using var context = await SeededAsync();
        await NewController(context).PutRecurringPayment("bill-1", Update(amount: -120m, Made));

        Assert.Equal(120m, Assert.Single(await DueAsync(context)).ScheduledAmount);
    }

    [Fact]
    public async Task AnAmountChangedAfterTheDueDate_LeavesWhatWasDue()
    {
        await using var context = await SeededAsync();
        await NewController(context).PutRecurringPayment("bill-1", Update(amount: -120m, "2026-08-04"));

        Assert.Equal(100m, Assert.Single(await DueAsync(context)).ScheduledAmount);
    }

    [Fact]
    public async Task ABillPausedOrDeletedBeforeTheDueDate_LeavesNothingDue()
    {
        await using var paused = await SeededAsync();
        await DueAsync(paused);
        await NewController(paused).ToggleActive("bill-1", new ToggleActiveDto { Active = false, MadeOn = Made });
        Assert.Empty(paused.RecurringPaymentOccurrences);

        await using var deleted = await SeededAsync();
        await DueAsync(deleted);
        await NewController(deleted).DeleteRecurringPayment("bill-1", Made);
        Assert.Empty(deleted.RecurringPaymentOccurrences);
    }

    [Fact]
    public async Task ABillResumedBeforeTheDueDate_IsAskedFor()
    {
        await using var context = await SeededAsync();
        (await context.RecurringPayments.SingleAsync()).Active = false;
        await context.SaveChangesAsync();

        await NewController(context).ToggleActive("bill-1", new ToggleActiveDto { Active = true, MadeOn = Made });

        Assert.Equal(Due, Assert.Single(await DueAsync(context)).OccurrenceDate);
    }

    [Fact]
    public async Task AnOlderChange_DoesNotReachBehindOneThatArrivedFirst()
    {
        await using var context = await SeededAsync();
        // Another device raised it to 150 on the 4th, once the bill of the 3rd was already due at 100.
        await NewController(context).PutRecurringPayment("bill-1", Update(amount: -150m, "2026-08-04"));

        await NewController(context).PutRecurringPayment("bill-1", Update(amount: -120m, Made));

        Assert.Equal(100m, Assert.Single(await DueAsync(context)).ScheduledAmount);
    }

    [Fact]
    public async Task ABillAlreadyPaid_StaysPaidWhenAnOlderChangeArrives()
    {
        await using var context = await SeededAsync();
        await NewSettlement(context).SettleAsync(
            "bill-1", Due, RecurringOccurrenceStatus.Paid, Due, "pay", accountId: "acc-main");

        await NewController(context).PutRecurringPayment("bill-1", Update(amount: -120m, Made));

        Assert.Empty(await DueAsync(context));
        Assert.Equal(-100m, (await context.Transactions.SingleAsync()).Amount);
    }

    private static async Task<List<RecurringPaymentOccurrence>> DueAsync(AppDbContext context)
    {
        var ledger = new RecurringOccurrenceLedgerService(context, Dates(), Clock());
        var due = await ledger.GetPendingDueAsync(await context.RecurringPayments.ToListAsync());
        await context.SaveChangesAsync();
        return due;
    }

    private static RecurringPaymentDto Bill(string? madeOn, decimal amount = -100m) => new()
    {
        Id = "bill-1",
        Name = "Internet",
        Amount = ObfuscationHelper.Obfuscate(amount),
        Frequency = "Monthly",
        Category = "Bills",
        LedgerCategory = "Essentials",
        AccountId = "acc-main",
        DueDate = Due.Day,
        StartDate = "2026-08-03",
        Active = true,
        PaymentMode = RecurringPaymentMode.Manual,
        MadeOn = madeOn,
    };

    private static UpdateRecurringPaymentDto Update(decimal amount, string madeOn) => new()
    {
        Id = "bill-1",
        Name = "Internet",
        Amount = ObfuscationHelper.Obfuscate(amount),
        Frequency = "Monthly",
        Category = "Bills",
        LedgerCategory = "Essentials",
        AccountId = "acc-main",
        DueDate = Due.Day,
        StartDate = "2026-07-03",
        Active = true,
        PaymentMode = RecurringPaymentMode.Manual,
        MadeOn = madeOn,
    };

    private static FinancialClock Clock() => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTimeProvider(new DateTimeOffset(Today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)));

    private static RecurringOccurrenceService Dates() => new(NullLogger<RecurringOccurrenceService>.Instance);

    private static RecurringPaymentsController NewController(AppDbContext context) => new(
        new RecurringPaymentService(context, clock: Clock()),
        new RecurringPaymentPayEarlyService(context, Dates(), new CycleBalanceService(context), Clock()))
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private static RecurringOccurrenceSettlementService NewSettlement(AppDbContext context)
    {
        var clock = Clock();
        var ledger = new RecurringOccurrenceLedgerService(context, Dates(), clock);
        var cycleBalances = new CycleBalanceService(context);
        return new RecurringOccurrenceSettlementService(context, ledger, new TransactionPersistenceService(
            context, cycleBalances, Dates(),
            new Services.Stability.StabilityRecoveryService(context, cycleBalances, clock), ledger, clock), clock);
    }

    private static async Task<AppDbContext> SeededAsync(bool withBill = true)
    {
        const string userId = "test-user";
        var context = TestHelpers.NewInMemoryContext();
        context.SetCurrentUser(userId);
        context.FinancialSettings.Add(new FinancialSetting { UserId = userId, CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills", UserId = userId, Name = "Bills" });
        context.LedgerAccounts.Add(
            new LedgerAccount { Id = "acc-main", UserId = userId, Name = "Maybank", Bucket = "Essentials", Kind = "Bank" });
        if (withBill)
            context.RecurringPayments.Add(new RecurringPayment
            {
                Id = "bill-1",
                UserId = userId,
                Name = "Internet",
                Amount = -100m,
                Frequency = "Monthly",
                Category = "Bills",
                LedgerCategory = "Essentials",
                StartDate = "2026-07-03",
                DueDate = Due.Day,
                PaymentMode = RecurringPaymentMode.Manual,
                AccountId = "acc-main",
                OccurrenceTrackingStartDate = new DateOnly(2026, 7, 10),
                Active = true
            });
        await context.SaveChangesAsync();
        return context;
    }

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }
}
