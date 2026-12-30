using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>Adding, editing and restoring a bill, and finishing one whose account has moved on.</summary>
public sealed class RecurringBillEditTests
{
    private static readonly DateOnly Today = new(2026, 8, 5);

    [Fact]
    public async Task ABillAddedBackByUndo_KeepsItsReminder()
    {
        await using var context = await SeededAsync();
        var bill = Bill("bill-new");
        bill.ReminderEnabled = true;
        bill.ReminderMode = "Daily";
        bill.ReminderLeadDays = 7;

        await NewController(context).PostRecurringPayment(bill);

        var saved = await context.RecurringPayments.SingleAsync(row => row.Id == "bill-new");
        Assert.True(saved.PushReminderEnabled);
        Assert.Equal("Daily", saved.PushReminderMode);
        Assert.Equal(7, saved.PushReminderLeadDays);
    }

    [Fact]
    public async Task ABillAddedWithAReminderNobodyOffers_IsSavedWithTheUsualOne()
    {
        await using var context = await SeededAsync();
        var bill = Bill("bill-new");
        bill.ReminderEnabled = true;
        bill.ReminderLeadDays = 30;

        await NewController(context).PostRecurringPayment(bill);

        var saved = await context.RecurringPayments.SingleAsync(row => row.Id == "bill-new");
        Assert.False(saved.PushReminderEnabled);
        Assert.Equal(1, saved.PushReminderLeadDays);
    }

    [Theory]
    [InlineData("", "2026-01-15", null)]
    [InlineData("Internet", "2026-02-31", null)]
    [InlineData("Internet", "2026-01-15", "2026-01-14")]
    public async Task ABillWithNoNameOrImpossibleDates_IsRefused(string name, string start, string? end)
    {
        await using var context = await SeededAsync();
        var bill = Bill("bill-new", name);
        bill.StartDate = start;
        bill.EndDate = end;

        var result = await NewController(context).PostRecurringPayment(bill);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.False(await context.RecurringPayments.AnyAsync(row => row.Id == "bill-new"));
    }

    [Fact]
    public async Task ANameTooLongForADueBill_IsRefused()
    {
        await using var context = await SeededAsync();

        var result = await NewController(context).PostRecurringPayment(Bill("bill-new", new string('x', 201)));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task AnEdit_LeavesWhatAnotherDeviceChangedMeanwhile()
    {
        await using var context = await SeededAsync();
        // Paused, moved to another account and given a new day on the web, after the phone last looked.
        var stored = await context.RecurringPayments.SingleAsync();
        stored.Active = false;
        stored.AccountId = "acc-second";
        stored.DueDate = 20;
        stored.StartDate = "2026-01-20";
        await context.SaveChangesAsync();

        var edit = Bill("bill-1", "Fibre internet");
        edit.Amount = ObfuscationHelper.Obfuscate(-120m);
        var result = await NewController(context).PutRecurringPayment("bill-1", Update(edit, seen: Bill("bill-1")));

        Assert.IsType<OkObjectResult>(result);
        var saved = await context.RecurringPayments.AsNoTracking().SingleAsync();
        Assert.Equal("Fibre internet", saved.Name);
        Assert.Equal(-120m, saved.Amount);
        Assert.False(saved.Active);
        Assert.Equal("acc-second", saved.AccountId);
        Assert.Equal(20, saved.DueDate);
        Assert.Equal("2026-01-20", saved.StartDate);
    }

    [Fact]
    public async Task AnEditFromAnAppThatDoesNotSayWhatItSaw_ReplacesTheBill()
    {
        await using var context = await SeededAsync();
        var stored = await context.RecurringPayments.SingleAsync();
        stored.AccountId = "acc-second";
        await context.SaveChangesAsync();

        await NewController(context).PutRecurringPayment("bill-1", Update(Bill("bill-1", "Fibre internet"), seen: null));

        Assert.Equal("acc-main", (await context.RecurringPayments.AsNoTracking().SingleAsync()).AccountId);
    }

    [Fact]
    public async Task ChangingTheBucketTakesItsAccountWithIt()
    {
        await using var context = await SeededAsync();
        var stored = await context.RecurringPayments.SingleAsync();
        stored.AccountId = "acc-second";
        await context.SaveChangesAsync();

        var edit = Bill("bill-1");
        edit.LedgerCategory = "Rewards";
        edit.AccountId = "acc-rewards";
        var result = await NewController(context).PutRecurringPayment("bill-1", Update(edit, seen: Bill("bill-1")));

        Assert.IsType<OkObjectResult>(result);
        var saved = await context.RecurringPayments.AsNoTracking().SingleAsync();
        Assert.Equal("Rewards", saved.LedgerCategory);
        Assert.Equal("acc-rewards", saved.AccountId);
    }

    [Fact]
    public async Task APartPaidNextBill_IsListedWithWhatItWasStartedWith()
    {
        await using var context = await SeededAsync();
        var next = new DateOnly(2026, 8, 15);
        await NewSettlement(context).SettleAsync("bill-1", next, RecurringOccurrenceStatus.Paid, Today,
            "part", accountId: "acc-main", requestedAmount: 40m);
        var edit = Bill("bill-1");
        edit.Amount = ObfuscationHelper.Obfuscate(-150m);
        edit.AccountId = "acc-second";
        await NewController(context).PutRecurringPayment("bill-1", Update(edit, seen: Bill("bill-1")));

        var listed = await ListedAsync(context);

        Assert.Equal("2026-08-15", listed.NextDueDate);
        Assert.Equal("acc-second", listed.AccountId);
        Assert.Equal("acc-main", listed.NextAccountId);
        Assert.Equal(100m, Read(listed.NextScheduledAmount));
        Assert.Equal(40m, Read(listed.NextPaidAmount));
    }

    [Fact]
    public async Task ANextBillNothingWasPaidOn_IsListedWithoutThem()
    {
        await using var context = await SeededAsync();

        var listed = await ListedAsync(context);

        Assert.Null(listed.NextAccountId);
        Assert.Null(listed.NextPaidAmount);
        Assert.Null(listed.NextScheduledAmount);
    }

    [Fact]
    public async Task ADueBillWhoseAccountWasClosed_CanBePaidFromAnOpenOne()
    {
        await using var context = await SeededAsync();
        var due = new DateOnly(2026, 7, 15);
        context.RecurringPaymentOccurrences.Add(Occurrence(due, "acc-main"));
        (await context.RecurringPayments.SingleAsync()).AccountId = "acc-second";
        (await context.LedgerAccounts.SingleAsync(account => account.Id == "acc-main")).IsArchived = true;
        await context.SaveChangesAsync();

        var result = await NewSettlement(context).SettleAsync("bill-1", due, RecurringOccurrenceStatus.Paid, Today,
            "pay", accountId: "acc-second");

        Assert.Equal(RecurringSettlementStatus.Success, result.Status);
        Assert.Equal("acc-second", result.Transaction!.AccountId);
        Assert.Equal("acc-second", result.Occurrence!.AccountId);
    }

    [Fact]
    public async Task ADueBillWhoseAccountWasClosed_StillKeepsToItsBucket()
    {
        await using var context = await SeededAsync();
        var due = new DateOnly(2026, 7, 15);
        context.RecurringPaymentOccurrences.Add(Occurrence(due, "acc-main"));
        (await context.LedgerAccounts.SingleAsync(account => account.Id == "acc-main")).IsArchived = true;
        await context.SaveChangesAsync();

        var result = await NewSettlement(context).SettleAsync("bill-1", due, RecurringOccurrenceStatus.Paid, Today,
            "pay", accountId: "acc-rewards");

        Assert.Equal(RecurringSettlementStatus.Invalid, result.Status);
        Assert.Equal("ledger_account_invalid", result.Code);
    }

    private static RecurringPaymentDto Bill(string id, string name = "Internet") => new()
    {
        Id = id,
        Name = name,
        Amount = ObfuscationHelper.Obfuscate(-100m),
        Frequency = "Monthly",
        Category = "Bills",
        LedgerCategory = "Essentials",
        AccountId = "acc-main",
        DueDate = 15,
        StartDate = "2026-01-15",
        Active = true,
        PaymentMode = RecurringPaymentMode.Manual,
    };

    private static UpdateRecurringPaymentDto Update(RecurringPaymentDto edit, RecurringPaymentDto? seen) => new()
    {
        Id = edit.Id,
        Name = edit.Name,
        Amount = edit.Amount,
        Frequency = edit.Frequency,
        Category = edit.Category,
        LedgerCategory = edit.LedgerCategory,
        AccountId = edit.AccountId,
        DueDate = edit.DueDate,
        StartDate = edit.StartDate,
        EndDate = edit.EndDate,
        Active = edit.Active,
        PaymentMode = edit.PaymentMode,
        Seen = seen,
    };

    private static RecurringPaymentOccurrence Occurrence(DateOnly date, string accountId) => new()
    {
        Id = $"occ-bill-1-{date:yyyyMMdd}",
        UserId = "test-user",
        RecurringPaymentId = "bill-1",
        OccurrenceDate = date,
        Name = "Internet",
        ScheduledAmount = 100m,
        Category = "Bills",
        LedgerCategory = "Essentials",
        AccountId = accountId,
        Status = RecurringOccurrenceStatus.Pending,
    };

    private static decimal? Read(string? amount) =>
        amount is not null && ObfuscationHelper.TryDeobfuscate(amount, out var value) ? value : null;

    private static async Task<RecurringPaymentDto> ListedAsync(AppDbContext context) =>
        Assert.Single(await RecurringPaymentsController.BuildRecurringPaymentDtosAsync(
            new RecurringPaymentService(context, clock: Clock()), NewPayEarly(context), CancellationToken.None));

    private static FinancialClock Clock() => new(
        TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
        new FixedTimeProvider(new DateTimeOffset(Today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)));

    private static RecurringOccurrenceService Dates() => new(NullLogger<RecurringOccurrenceService>.Instance);

    private static RecurringPaymentPayEarlyService NewPayEarly(AppDbContext context) =>
        new(context, Dates(), new CycleBalanceService(context), Clock());

    private static RecurringPaymentsController NewController(AppDbContext context) => new(
        new RecurringPaymentService(context, clock: Clock()), NewPayEarly(context))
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

    private static async Task<AppDbContext> SeededAsync()
    {
        const string userId = "test-user";
        var context = TestHelpers.NewInMemoryContext();
        context.SetCurrentUser(userId);
        context.FinancialSettings.Add(new FinancialSetting { UserId = userId, CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills", UserId = userId, Name = "Bills" });
        context.LedgerAccounts.AddRange(
            new LedgerAccount { Id = "acc-main", UserId = userId, Name = "Maybank", Bucket = "Essentials", Kind = "Bank" },
            new LedgerAccount { Id = "acc-second", UserId = userId, Name = "CIMB", Bucket = "Essentials", Kind = "Bank" },
            new LedgerAccount { Id = "acc-rewards", UserId = userId, Name = "Fun money", Bucket = "Rewards", Kind = "Bank" });
        context.RecurringPayments.Add(new RecurringPayment
        {
            Id = "bill-1",
            UserId = userId,
            Name = "Internet",
            Amount = -100m,
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            StartDate = "2026-01-15",
            DueDate = 15,
            PaymentMode = RecurringPaymentMode.Manual,
            AccountId = "acc-main",
            OccurrenceTrackingStartDate = Today,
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
