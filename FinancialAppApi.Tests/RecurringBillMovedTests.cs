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
/// A bill of the 5th whose due day is moved. A month that already has a date isn't asked for again on
/// the new day, and a bill still owed keeps being asked for: on its new day, or on the old one when the
/// new day has passed. Each test moves the clock on to
/// <see cref="Later"/> and reads every date asked for until then.
/// </summary>
public sealed class RecurringBillMovedTests
{
    private static readonly DateOnly Later = new(2026, 10, 31);
    private static readonly DateOnly August5 = new(2026, 8, 5);
    private static readonly DateOnly September5 = new(2026, 9, 5);

    [Theory]
    [InlineData(RecurringOccurrenceStatus.Paid)]
    [InlineData(RecurringOccurrenceStatus.Discarded)]
    public async Task PaidOrSkippedThenMovedLaterInTheMonth_StartsWithTheNextMonth(string status)
    {
        await using var app = await App.StartAsync(new(2026, 8, 5));
        await app.SettleAsync(August5, status);

        app.Today = new(2026, 8, 10);
        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        Assert.Equal(new DateOnly(2026, 9, 20), await app.NextAsync());
        Assert.Equal(["2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Theory]
    [InlineData("2026-08-20", "2026-09-20", "2026-10-20")]
    [InlineData("2026-08-04", "2026-09-04", "2026-10-04")]
    public async Task PaidEarlyThenMoved_StartsWithTheNextMonth(string start, string first, string second)
    {
        await using var app = await App.StartAsync(new(2026, 8, 3));
        await app.SettleAsync(August5);

        await app.EditAsync(bill => bill.MoveTo(start));

        Assert.Equal([first, second], await app.AskedAsync());
    }

    [Fact]
    public async Task DueAndUnpaidThenMoved_KeepsAskingForThatDateOnly()
    {
        await using var app = await App.StartAsync(new(2026, 8, 10));

        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        Assert.Equal(["2026-08-05", "2026-09-20", "2026-10-20"], await app.AskedAsync());
        // The date it was due on isn't on the new schedule, and can still be paid.
        await app.SettleAsync(August5);
        Assert.Equal(["2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task NotDueYetThenMovedLater_AsksOnceOnTheNewDay()
    {
        await using var app = await App.StartAsync(new(2026, 8, 3));
        await app.ReadMonthAsync();

        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        Assert.Equal(new DateOnly(2026, 8, 20), await app.NextAsync());
        Assert.Equal(["2026-08-20", "2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task PaidThenMovedToAnEarlierDayOrAnotherMonth_AsksFromTheNextNewDate()
    {
        await using var earlier = await App.StartAsync(new(2026, 8, 10));
        await earlier.SettleAsync(August5);
        await earlier.EditAsync(bill => bill.MoveTo("2026-08-02"));
        Assert.Equal(["2026-09-02", "2026-10-02"], await earlier.AskedAsync());

        await using var another = await App.StartAsync(new(2026, 8, 10));
        await another.SettleAsync(August5);
        await another.EditAsync(bill => bill.MoveTo("2026-10-15"));
        Assert.Equal(["2026-10-15"], await another.AskedAsync());
    }

    [Theory]
    [InlineData("2026-08-03")]
    [InlineData("2026-08-10")]
    public async Task PartPaidThenMoved_KeepsAskingForTheRestOnItsOwnDate(string day)
    {
        await using var app = await App.StartAsync(DateOnly.Parse(day));
        await app.SettleAsync(August5, amount: 40m);

        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        if (day == "2026-08-03") Assert.Equal(August5, await app.NextAsync());
        Assert.Equal(["2026-08-05", "2026-09-20", "2026-10-20"], await app.AskedAsync());
        await app.SettleAsync(August5, amount: 60m);
        Assert.Equal(["2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task APaymentDeletedAfterTheMove_IsAskedForAgainOnItsOwnDateOnly()
    {
        await using var app = await App.StartAsync(new(2026, 8, 3));
        var payment = await app.SettleAsync(August5);
        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        await app.DeletePaymentAsync(payment);

        Assert.Equal(August5, await app.NextAsync());
        Assert.Equal(["2026-08-05", "2026-09-20", "2026-10-20"], await app.AskedAsync());

        await app.SettleAsync(August5);
        Assert.Equal(["2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task AMonthLeftOpenBeforeOnePaidEarly_IsStillAskedForOnTheNewDay()
    {
        await using var app = await App.StartAsync(new(2026, 8, 3));
        var august = await app.SettleAsync(August5);
        await app.SettleAsync(September5);
        await app.DeletePaymentAsync(august);

        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));
        Assert.Equal(["2026-08-20", "2026-10-20"], await app.AskedAsync());

        // Later changes keep August open, on the terms and the day the bill has by then.
        await app.EditAsync(bill => bill.Amount = -120m);
        await app.EditAsync(bill => bill.MoveTo("2026-08-25"));
        Assert.Equal(["2026-08-25", "2026-10-25"], await app.AskedAsync());
        Assert.Equal(120m, await app.AmountOnAsync(new(2026, 8, 25)));

        await app.PauseAsync();
        Assert.Empty(await app.AskedAsync());
        await app.ResumeAsync();
        Assert.Equal(["2026-08-25", "2026-10-25"], await app.AskedAsync());
    }

    [Fact]
    public async Task ChangesBeforeOrAfterTheMove_DoNotBringTheMonthBack()
    {
        await using var app = await App.StartAsync(new(2026, 8, 6));
        await app.SettleAsync(August5);
        await app.EditAsync(bill => bill.Name = "Fibre");

        app.Today = new(2026, 8, 8);
        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));
        app.Today = new(2026, 8, 9);
        await app.EditAsync(bill => bill.MoveTo("2026-08-25"));
        await app.EditAsync(bill => bill.Amount = -120m);
        Assert.Equal(["2026-09-25", "2026-10-25"], await app.AskedAsync());

        app.Today = new(2026, 8, 12);
        await app.PauseAsync();
        await app.EditAsync(bill => bill.MoveTo("2026-08-28"));
        app.Today = new(2026, 8, 14);
        await app.ResumeAsync();
        Assert.Equal(["2026-09-28", "2026-10-28"], await app.AskedAsync());
    }

    [Fact]
    public async Task ABillPausedBeforeItWasDue_IsAskedForOnceItIsResumedOnItsNewDay()
    {
        await using var app = await App.StartAsync(new(2026, 8, 3));
        await app.PauseAsync();
        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));
        app.Today = new(2026, 8, 12);
        await app.ResumeAsync();

        Assert.Equal(["2026-08-20", "2026-09-20", "2026-10-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task AMovedBillDeletedAndAddedBack_IsNotAskedForTwice()
    {
        await using var paid = await App.StartAsync(new(2026, 8, 10));
        await paid.SettleAsync(August5);
        await paid.EditAsync(bill => bill.MoveTo("2026-08-20"));
        await paid.DeleteAndAddBackAsync();
        Assert.Equal(["2026-09-20", "2026-10-20"], await paid.AskedAsync());

        await using var owed = await App.StartAsync(new(2026, 8, 10));
        await owed.EditAsync(bill => bill.MoveTo("2026-08-20"));
        await owed.DeleteAndAddBackAsync();
        Assert.Equal(["2026-08-05", "2026-09-20", "2026-10-20"], await owed.AskedAsync());

        // Also when it was put off to next month before, and is moved back into this one after.
        await using var later = await App.StartAsync(new(2026, 8, 10));
        await later.SettleAsync(August5);
        await later.EditAsync(bill => bill.MoveTo("2026-09-20"));
        await later.DeleteAndAddBackAsync();
        await later.EditAsync(bill => bill.MoveTo("2026-08-20"));
        Assert.Equal(["2026-09-20", "2026-10-20"], await later.AskedAsync());
    }

    [Fact]
    public async Task AMoveMadeOffline_FollowsWhatWasPaidMeanwhile()
    {
        // Moved on the 3rd with no connection, and paid from another device on the 5th.
        await using var paid = await App.StartAsync(new(2026, 8, 5));
        await paid.SettleAsync(August5);
        paid.Today = new(2026, 8, 12);
        await paid.EditAsync(bill => bill.MoveTo("2026-08-20"), madeOn: "2026-08-03");
        Assert.Equal(["2026-09-20", "2026-10-20"], await paid.AskedAsync());

        // Not paid by then: it was moved before it was due, so only the new day is asked for.
        await using var moved = await App.StartAsync(new(2026, 8, 5));
        await moved.ReadMonthAsync();
        moved.Today = new(2026, 8, 12);
        await moved.EditAsync(bill => bill.MoveTo("2026-08-20"), madeOn: "2026-08-03");
        Assert.Equal(["2026-08-20", "2026-09-20", "2026-10-20"], await moved.AskedAsync());

        // Paid on the 5th and moved to the 8th on the 6th, sent once the 8th had passed.
        await using var passed = await App.StartAsync(new(2026, 8, 5));
        await passed.SettleAsync(August5);
        passed.Today = new(2026, 8, 12);
        await passed.EditAsync(bill => bill.MoveTo("2026-08-08"), madeOn: "2026-08-06");
        Assert.Equal(["2026-09-08", "2026-10-08"], await passed.AskedAsync());
    }

    [Theory]
    [InlineData("2026-08-02")]
    [InlineData("2025-08-02")]
    [InlineData("2026-09-02")]
    public async Task StillToComeWhenItsNewDayHasPassed_StaysOnTheOldDayThisMonth(string start)
    {
        await using var app = await App.StartAsync(new(2026, 8, 4));
        if (start == "2025-08-02") await app.ReadMonthAsync();

        await app.EditAsync(bill => bill.MoveTo(start));

        var bill = await app.ReadBillAsync();
        Assert.Equal(("2026-08-05", "2026-09-01"), (bill.NextDueDate, bill.TrackedFrom));
        Assert.Equal(["2026-08-05", "2026-09-02", "2026-10-02"], await app.AskedAsync());
        await app.SettleAsync(August5);
        Assert.Equal(["2026-09-02", "2026-10-02"], await app.AskedAsync());
    }

    [Fact]
    public async Task ABillLeftOnItsOldDay_FollowsTheChangesMadeAfter()
    {
        await using var app = await App.StartAsync(new(2026, 8, 4));
        await app.EditAsync(bill => bill.MoveTo("2026-08-02"));

        await app.EditAsync(bill => bill.Amount = -120m);
        Assert.Equal(["2026-08-05", "2026-09-02", "2026-10-02"], await app.AskedAsync());
        Assert.Equal(120m, await app.AmountOnAsync(August5));

        await app.PauseAsync();
        Assert.Empty(await app.AskedAsync());
        await app.ResumeAsync();
        await app.DeleteAndAddBackAsync();
        Assert.Equal(["2026-08-05", "2026-09-02", "2026-10-02"], await app.AskedAsync());

        // A day still to come this month takes over, and putting the first one back undoes it all.
        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));
        Assert.Equal(["2026-08-20", "2026-09-20", "2026-10-20"], await app.AskedAsync());
        await app.EditAsync(bill => bill.MoveTo("2026-08-02"));
        Assert.Equal(["2026-08-20", "2026-09-02", "2026-10-02"], await app.AskedAsync());
        await app.EditAsync(bill => bill.MoveTo("2025-08-05"));
        Assert.Equal(["2026-08-05", "2026-09-05", "2026-10-05"], await app.AskedAsync());
    }

    [Fact]
    public async Task ABillThatEndsOrHasNotBegun_IsNotLeftOnItsOldDay()
    {
        await using var ended = await App.StartAsync(new(2026, 8, 4));
        await ended.EditAsync(bill =>
        {
            bill.MoveTo("2025-08-02");
            bill.EndDate = "2026-08-04";
        });
        Assert.Empty(await ended.AskedAsync());

        // Its first date is put off to September.
        await using var postponed = await App.StartAsync(new(2026, 8, 4));
        await postponed.EditAsync(bill => bill.MoveTo("2026-08-05"));
        await postponed.EditAsync(bill => bill.MoveTo("2026-09-02"));
        Assert.Equal(["2026-09-02", "2026-10-02"], await postponed.AskedAsync());
    }

    [Fact]
    public async Task MovedOfflineToADayThatHadPassed_KeepsThisMonthUnlessItWasPaidMeanwhile()
    {
        await using var owed = await App.StartAsync(new(2026, 8, 12));
        await owed.EditAsync(bill => bill.MoveTo("2026-08-02"), madeOn: "2026-08-04");
        Assert.Equal(["2026-08-05", "2026-09-02", "2026-10-02"], await owed.AskedAsync());

        await using var paid = await App.StartAsync(new(2026, 8, 5));
        await paid.SettleAsync(August5);
        paid.Today = new(2026, 8, 12);
        await paid.EditAsync(bill => bill.MoveTo("2026-08-02"), madeOn: "2026-08-04");
        Assert.Equal(["2026-09-02", "2026-10-02"], await paid.AskedAsync());
    }

    [Fact]
    public async Task AYearlyBillStillToCome_StaysUnlessItsNewDayIsLaterThisYear()
    {
        await using var passed = await App.StartAsync(new(2026, 8, 4), "Annually");
        await passed.EditAsync(bill => bill.MoveTo("2026-03-02"));
        Assert.Equal(["2026-08-05"], await passed.AskedAsync());
        await passed.SettleAsync(August5);
        Assert.Equal(new DateOnly(2027, 3, 2), await passed.NextAsync());

        await using var later = await App.StartAsync(new(2026, 8, 4), "Annually");
        await later.EditAsync(bill => bill.MoveTo("2026-10-02"));
        Assert.Equal(["2026-10-02"], await later.AskedAsync());
    }

    [Fact]
    public async Task ABillMadeYearlyThisMonth_IsStillAskedForUnlessItStartsLater()
    {
        await using var now = await App.StartAsync(new(2026, 8, 4));
        await now.EditAsync(bill => MadeYearly(bill, "2026-08-02"));
        Assert.Equal(["2026-08-05"], await now.AskedAsync());

        await using var later = await App.StartAsync(new(2026, 8, 4));
        await later.EditAsync(bill => MadeYearly(bill, "2026-11-02"));
        Assert.Empty(await later.AskedAsync());

        static void MadeYearly(RecurringPayment bill, string start)
        {
            bill.Frequency = "Annually";
            bill.MoveTo(start);
        }
    }

    [Fact]
    public async Task ABillMadeYearly_IsANewArrangementAndIsAskedForFromItsFirstDate()
    {
        await using var app = await App.StartAsync(new(2026, 8, 10));
        await app.SettleAsync(August5);
        await app.EditAsync(bill =>
        {
            bill.Frequency = "Annually";
            bill.MoveTo("2026-08-20");
        });
        await app.EditAsync(bill => bill.Name = "Fibre, yearly");

        Assert.Equal(["2026-08-20"], await app.AskedAsync());
    }

    [Fact]
    public async Task ABillMadeMonthly_IsNotAskedForInAMonthAlreadyPaid()
    {
        await using var yearly = await App.StartAsync(new(2026, 8, 10), "Annually");
        await yearly.SettleAsync(August5);
        await yearly.EditAsync(MadeMonthly);
        Assert.Equal(["2026-09-20", "2026-10-20"], await yearly.AskedAsync());

        // Moved, made yearly by mistake and put back.
        await using var putBack = await App.StartAsync(new(2026, 8, 10));
        await putBack.SettleAsync(August5);
        await putBack.EditAsync(MadeMonthly);
        await putBack.EditAsync(bill => bill.Frequency = "Annually");
        await putBack.EditAsync(MadeMonthly);
        Assert.Equal(["2026-09-20", "2026-10-20"], await putBack.AskedAsync());

        static void MadeMonthly(RecurringPayment bill)
        {
            bill.Frequency = "Monthly";
            bill.MoveTo("2026-08-20");
        }
    }

    [Fact]
    public async Task TheBillSaysFromWhenItIsAskedFor()
    {
        await using var app = await App.StartAsync(new(2026, 8, 10));
        await app.SettleAsync(August5);
        Assert.Equal("2026-07-25", (await app.ReadBillAsync()).TrackedFrom);

        await app.EditAsync(bill => bill.MoveTo("2026-08-20"));

        var moved = await app.ReadBillAsync();
        Assert.Equal(("2026-09-01", "2026-09-20"), (moved.TrackedFrom, moved.NextDueDate));
    }

    [Fact]
    public async Task AYearlyBillPaidThenMoved_IsAskedForAgainOnlyInAnotherMonth()
    {
        await using var sameMonth = await App.StartAsync(new(2026, 8, 10), "Annually");
        await sameMonth.SettleAsync(August5);
        await sameMonth.EditAsync(bill => bill.MoveTo("2026-08-20"));
        Assert.Empty(await sameMonth.AskedAsync());
        Assert.Equal(new DateOnly(2027, 8, 20), await sameMonth.NextAsync());

        await using var laterMonth = await App.StartAsync(new(2026, 8, 10), "Annually");
        await laterMonth.SettleAsync(August5);
        await laterMonth.EditAsync(bill => bill.MoveTo("2026-10-20"));
        Assert.Equal(["2026-10-20"], await laterMonth.AskedAsync());
    }

    private sealed class App(AppDbContext context, DateOnly today) : IAsyncDisposable
    {
        private int _payments;

        public DateOnly Today { get; set; } = today;

        public static async Task<App> StartAsync(DateOnly today, string frequency = "Monthly")
        {
            const string userId = "test-user";
            var context = TestHelpers.NewInMemoryContext();
            context.SetCurrentUser(userId);
            context.FinancialSettings.Add(new FinancialSetting { UserId = userId, CycleDay = 25 });
            context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills", UserId = userId, Name = "Bills" });
            context.LedgerAccounts.Add(
                new LedgerAccount { Id = "acc-main", UserId = userId, Name = "Maybank", Bucket = "Essentials", Kind = "Bank" });
            var bill = NewBill();
            bill.UserId = userId;
            bill.Frequency = frequency;
            bill.OccurrenceTrackingStartDate = new DateOnly(2026, 7, 25);
            context.RecurringPayments.Add(bill);
            await context.SaveChangesAsync();
            return new App(context, today);
        }

        public async Task EditAsync(Action<RecurringPayment> change, string? madeOn = null)
        {
            context.ChangeTracker.Clear();
            var bill = await context.RecurringPayments.AsNoTracking().SingleAsync();
            change(bill);
            var response = await Controller().PutRecurringPayment(bill.Id, new UpdateRecurringPaymentDto
            {
                Id = bill.Id,
                Name = bill.Name,
                Amount = ObfuscationHelper.Obfuscate(bill.Amount),
                Frequency = bill.Frequency,
                Category = bill.Category,
                LedgerCategory = bill.LedgerCategory,
                AccountId = bill.AccountId,
                DueDate = bill.DueDate,
                StartDate = bill.StartDate,
                EndDate = bill.EndDate,
                Active = bill.Active,
                PaymentMode = bill.PaymentMode,
                MadeOn = madeOn,
            });
            Assert.IsNotType<BadRequestObjectResult>(response);
        }

        public async Task<string> SettleAsync(
            DateOnly date, string status = RecurringOccurrenceStatus.Paid, decimal? amount = null)
        {
            context.ChangeTracker.Clear();
            var paid = await Settlement().SettleAsync("bill-1", date, status, Today, $"pay-{++_payments}",
                requestedAmount: amount, accountId: "acc-main");
            Assert.True(paid.Status == RecurringSettlementStatus.Success, paid.Message);
            return paid.Transaction!.Id;
        }

        public async Task DeletePaymentAsync(string id)
        {
            context.ChangeTracker.Clear();
            Assert.Equal(TransactionMutationStatus.Deleted, (await Transactions().DeleteTransactionAsync(id)).Status);
        }

        public Task PauseAsync() => SetActiveAsync(false);
        public Task ResumeAsync() => SetActiveAsync(true);

        private async Task SetActiveAsync(bool active)
        {
            context.ChangeTracker.Clear();
            await Controller().ToggleActive("bill-1", new ToggleActiveDto { Active = active });
        }

        public async Task DeleteAndAddBackAsync()
        {
            context.ChangeTracker.Clear();
            var bill = await context.RecurringPayments.AsNoTracking().SingleAsync();
            await Controller().DeleteRecurringPayment(bill.Id);
            context.ChangeTracker.Clear();
            bill.OccurrenceTrackingStartDate = default;
            await new RecurringPaymentService(context, clock: Clock(Today)).CreateRecurringPaymentAsync(bill);
        }

        public async Task ReadMonthAsync()
        {
            var bills = await context.RecurringPayments.ToListAsync();
            await Ledger(Today).GetRangeAsync(bills, new(Today.Year, Today.Month, 1), new(Today.Year, Today.Month, 28));
        }

        public async Task<DateOnly?> NextAsync()
        {
            context.ChangeTracker.Clear();
            return (await Ledger(Today).GetNextPendingAsync(
                await context.RecurringPayments.SingleAsync(), Today, includeFrom: true))?.OccurrenceDate;
        }

        public async Task<RecurringPaymentDto> ReadBillAsync()
        {
            context.ChangeTracker.Clear();
            var bills = Assert.IsType<OkObjectResult>((await Controller().GetRecurringPayments()).Result);
            return Assert.Single((IEnumerable<RecurringPaymentDto>)bills.Value!);
        }

        public async Task<decimal?> AmountOnAsync(DateOnly date) =>
            (await context.RecurringPaymentOccurrences.AsNoTracking().SingleAsync(row => row.OccurrenceDate == date)).ScheduledAmount;

        /// <summary>Every date asked for by the end of October. What that adds is taken out again.</summary>
        public async Task<string[]> AskedAsync()
        {
            context.ChangeTracker.Clear();
            var before = await context.RecurringPaymentOccurrences.AsNoTracking().Select(row => row.Id).ToListAsync();
            var due = await Ledger(Later).GetPendingDueAsync(await context.RecurringPayments.ToListAsync());
            var asked = due.Select(row => row.OccurrenceDate.ToString("yyyy-MM-dd")).ToArray();
            context.ChangeTracker.Clear();
            context.RemoveRange(await context.RecurringPaymentOccurrences.Where(row => !before.Contains(row.Id)).ToListAsync());
            await context.SaveChangesAsync();
            return asked;
        }

        public ValueTask DisposeAsync() => context.DisposeAsync();

        private RecurringOccurrenceLedgerService Ledger(DateOnly day) => new(context, Dates(), Clock(day));

        private RecurringPaymentsController Controller() => new(
            new RecurringPaymentService(context, clock: Clock(Today)),
            new RecurringPaymentPayEarlyService(context, Dates(), new CycleBalanceService(context), Clock(Today)))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        private TransactionPersistenceService Transactions(RecurringOccurrenceLedgerService? ledger = null)
        {
            var balances = new CycleBalanceService(context);
            return new TransactionPersistenceService(context, balances, Dates(),
                new Services.Stability.StabilityRecoveryService(context, balances, Clock(Today)),
                ledger ?? Ledger(Today), Clock(Today));
        }

        private RecurringOccurrenceSettlementService Settlement()
        {
            var ledger = Ledger(Today);
            return new RecurringOccurrenceSettlementService(context, ledger, Transactions(ledger), Clock(Today));
        }

        private static RecurringOccurrenceService Dates() => new(NullLogger<RecurringOccurrenceService>.Instance);

        private static FinancialClock Clock(DateOnly day) => new(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)));
    }

    private static RecurringPayment NewBill() => new()
    {
        Id = "bill-1",
        Name = "Internet",
        Amount = -100m,
        Frequency = "Monthly",
        Category = "Bills",
        LedgerCategory = "Essentials",
        StartDate = "2025-08-05",
        DueDate = 5,
        PaymentMode = RecurringPaymentMode.Manual,
        AccountId = "acc-main",
        Active = true
    };

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }
}

file static class MovedBill
{
    // The form has one date for this: the bill's start, whose day is its due day.
    public static void MoveTo(this RecurringPayment bill, string start) =>
        (bill.StartDate, bill.DueDate) = (start, DateOnly.Parse(start).Day);
}
