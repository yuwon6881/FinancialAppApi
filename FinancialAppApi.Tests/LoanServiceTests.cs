using FinancialAppApi.Services;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Loans;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests;

public sealed class LoanServiceTests
{
    [Fact]
    public async Task GetLoansAsync_ReplaysLinkedSettlementHistory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        context.Transactions.Add(new Transaction
        {
            Id = "tx-loan-1",
            Date = new DateTime(2026, 1, 2),
            PostedAt = new DateTime(2026, 1, 2),
            Description = "Loan bill",
            Category = "Bills",
            LedgerCategory = "Essentials",
            Amount = -100m,
            RecurringPaymentId = "bill-loan",
            RecurringOccurrenceDate = new DateOnly(2026, 1, 1)
        });
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Equal(900m, view.Replay.OutstandingBalance);
        Assert.Equal("Monthly", view.RecurringPayment?.Frequency);
        Assert.Equal(new DateOnly(2026, 1, 1), view.Replay.Payments[0].OccurrenceDate);
    }

    [Fact]
    public async Task GetLoansAsync_SurvivesDanglingRecurringPaymentLink()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Null(view.RecurringPayment);
        Assert.Equal("bill-loan", view.Loan.RecurringPaymentId);
        Assert.Equal(LoanScheduleStatus.Incomplete, view.Loan.ScheduleStatus);
        Assert.Empty(view.Replay.FutureSchedule);
    }

    [Fact]
    public async Task GetLoansAsync_TreatsDiscardedLedgerCategoryCaseInsensitively()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        context.Transactions.Add(new Transaction
        {
            Id = "tx-loan-discarded",
            Date = new DateTime(2026, 1, 2),
            PostedAt = new DateTime(2026, 1, 2),
            Description = "Discarded loan bill",
            Category = "Bills",
            LedgerCategory = "discarded",
            Amount = -100m,
            RecurringPaymentId = "bill-loan",
            RecurringOccurrenceDate = new DateOnly(2026, 1, 1)
        });
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Empty(view.Replay.Payments);
        Assert.Equal(1000m, view.Replay.OutstandingBalance);
    }

    [Fact]
    public async Task CreateLoanAsync_RejectsASecondLoanForTheSameBill()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();

        var second = NewLoan();
        second.Id = "loan-two";
        var result = await new LoanService(context).CreateLoanAsync(second);

        Assert.Equal(LoanMutationStatus.RecurringPaymentAlreadyLinked, result.Status);
    }

    [Theory]
    [InlineData(RecurringPaymentAmountMode.Manual)]
    [InlineData(RecurringPaymentAmountMode.Last)]
    [InlineData(RecurringPaymentAmountMode.Average)]
    public async Task CreateLoanAsync_RejectsAVariableBill(string amountMode)
    {
        // A variable bill re-estimates its amount from paid history, but a loan's bill amount is
        // its replay threshold, so loan schedules stay fixed (LOAN-16).
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        payment.AmountMode = amountMode;
        context.RecurringPayments.Add(payment);
        await context.SaveChangesAsync();

        var result = await new LoanService(context).CreateLoanAsync(NewLoan());

        Assert.Equal(LoanMutationStatus.Invalid, result.Status);
        Assert.Empty(context.Loans);
    }

    [Fact]
    public async Task CreateLoanAsync_CapturesTheBillCadence()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        await context.SaveChangesAsync();

        var loan = NewLoan();
        loan.ScheduleFrequency = null;
        loan.ScheduleDueDay = null;
        loan.ScheduleStartDate = null;
        loan.ScheduleStatus = LoanScheduleStatus.Incomplete;

        var result = await new LoanService(context).CreateLoanAsync(loan);

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal("Monthly", result.View!.Loan.ScheduleFrequency);
        Assert.Equal(1, result.View.Loan.ScheduleDueDay);
        Assert.Equal(new DateOnly(2026, 1, 1), result.View.Loan.ScheduleStartDate);
        Assert.Equal(LoanScheduleStatus.Complete, result.View.Loan.ScheduleStatus);
        Assert.Empty(context.Transactions);
    }

    [Fact]
    public async Task CreateLoanAsync_UsesLinkedBillEndDateAsThePaymentCount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        payment.EndDate = "2026-06-01";
        context.RecurringPayments.Add(payment);
        await context.SaveChangesAsync();

        var result = await new LoanService(context).CreateLoanAsync(NewLoan());

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal(6, result.View!.Loan.TermPeriods);
    }

    [Fact]
    public async Task CreateLoanAsync_BackfillsMissingBillEndDateFromPaymentCount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        await context.SaveChangesAsync();

        var result = await new LoanService(context).CreateLoanAsync(NewLoan());

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal("2026-10-01", (await context.RecurringPayments.FindAsync("bill-loan"))!.EndDate);
    }

    [Fact]
    public async Task UpdateLoanAsync_RelinksAndReplaysOnlyTheNewBillsHistory()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var otherPayment = NewPayment();
        otherPayment.Id = "bill-other";
        otherPayment.Name = "Other bill";
        context.RecurringPayments.AddRange(NewPayment(), otherPayment);
        context.Loans.Add(NewLoan());
        context.Transactions.AddRange(
            new Transaction
            {
                Id = "tx-old",
                Date = new DateTime(2026, 1, 2),
                PostedAt = new DateTime(2026, 1, 2),
                Description = "Old bill",
                Category = "Bills",
                LedgerCategory = "Essentials",
                Amount = -400m,
                RecurringPaymentId = "bill-loan",
                RecurringOccurrenceDate = new DateOnly(2026, 1, 1)
            },
            new Transaction
            {
                Id = "tx-new",
                Date = new DateTime(2026, 1, 2),
                PostedAt = new DateTime(2026, 1, 2),
                Description = "New bill",
                Category = "Bills",
                LedgerCategory = "Essentials",
                Amount = -100m,
                RecurringPaymentId = "bill-other",
                RecurringOccurrenceDate = new DateOnly(2026, 1, 1)
            });
        await context.SaveChangesAsync();

        var updated = NewLoan();
        updated.RecurringPaymentId = "bill-other";

        var result = await new LoanService(context).UpdateLoanAsync(updated.Id, updated);

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal("bill-other", result.View!.Loan.RecurringPaymentId);
        Assert.Equal(900m, result.View.Replay.OutstandingBalance);
        Assert.Equal("bill-loan", (await context.Transactions.FindAsync("tx-old"))!.RecurringPaymentId);
        Assert.Equal("bill-other", (await context.Transactions.FindAsync("tx-new"))!.RecurringPaymentId);
    }

    [Fact]
    public async Task UpdateLoanAsync_PreservesCapturedCadenceWhenTheLinkDoesNotChange()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        context.RecurringPayments.Add(payment);
        var loan = NewLoan();
        loan.ScheduleDueDay = 15;
        context.Loans.Add(loan);
        await context.SaveChangesAsync();

        payment.DueDate = 20;
        await context.SaveChangesAsync();

        var updated = NewLoan();
        updated.OpeningPrincipal = 1200m;

        var result = await new LoanService(context).UpdateLoanAsync(updated.Id, updated);

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal(15, result.View!.Loan.ScheduleDueDay);
    }

    [Fact]
    public async Task UpdateLoanAsync_ChangingPaymentCountUpdatesTheBillEndDate()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();
        var updated = NewLoan();
        updated.TermPeriods = 24;

        var result = await new LoanService(context).UpdateLoanAsync(updated.Id, updated);

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal("2027-12-01", (await context.RecurringPayments.FindAsync("bill-loan"))!.EndDate);
    }

    [Fact]
    public async Task UpdateLoanAsync_PersistsRateBasisWhenOnlyTheNameChanges()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        var loan = NewLoan();
        loan.RateBasis = LoanRateBasis.Monthly;
        context.Loans.Add(loan);
        await context.SaveChangesAsync();

        var updated = NewLoan();
        updated.Name = "Renamed loan";
        updated.RateBasis = LoanRateBasis.Monthly;

        var result = await new LoanService(context).UpdateLoanAsync(updated.Id, updated);

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        Assert.Equal(LoanRateBasis.Monthly, result.View!.Loan.RateBasis);
        Assert.Equal(LoanRateBasis.Monthly, (await context.Loans.FindAsync(loan.Id))!.RateBasis);
    }

    [Fact]
    public async Task GetLoansAsync_UsesCapturedCadenceAfterTheBillChanges()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        payment.DueDate = 15;
        context.RecurringPayments.Add(payment);
        var loan = NewLoan();
        loan.ScheduleDueDay = 15;
        context.Loans.Add(loan);
        await context.SaveChangesAsync();

        payment.Frequency = "Annually";
        payment.DueDate = 20;
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Equal("Annually", view.RecurringPayment?.Frequency);
        Assert.Equal("Monthly", view.Loan.ScheduleFrequency);
        Assert.Equal(15, view.Loan.ScheduleDueDay);
        Assert.Equal(new DateOnly(2026, 1, 15), view.Replay.FutureSchedule[0].OccurrenceDate);
    }

    [Fact]
    public async Task GetLoansAsync_MarksLegacyUntaggedHistoryIncomplete()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        context.Transactions.Add(new Transaction
        {
            Id = "tx-legacy-loan",
            Date = new DateTime(2026, 1, 2),
            PostedAt = new DateTime(2026, 1, 2),
            Description = "Legacy loan bill",
            Category = "Bills",
            LedgerCategory = "Essentials",
            Amount = -100m,
            RecurringPaymentId = "bill-loan",
            RecurringOccurrenceDate = null
        });
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Equal(LoanScheduleStatus.Incomplete, view.Loan.ScheduleStatus);
        Assert.Empty(view.Replay.FutureSchedule);
    }

    [Fact]
    public async Task ListPreview_MatchesTheFullReplayWithoutRetainingEveryScheduleRow()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();
        var service = new LoanService(context);

        var preview = Assert.Single(await service.GetLoansAsync());
        var full = Assert.IsType<LoanView>(await service.GetLoanAsync("loan-one"));

        Assert.Equal(6, preview.Replay.FutureSchedule.Count);
        Assert.True(full.Replay.FutureSchedule.Count > preview.Replay.FutureSchedule.Count);
        Assert.Equal(full.Replay.FutureSchedule.Take(6), preview.Replay.FutureSchedule);
        Assert.Equal(full.Replay.OutstandingBalance, preview.Replay.OutstandingBalance);
        Assert.Equal(full.Replay.TotalScheduledInterest, preview.Replay.TotalScheduledInterest);
        Assert.Equal(full.Replay.PayoffDate, preview.Replay.PayoffDate);
    }

    // A standing payoff, not the linked bill's Active flag, is what says a loan is settled. The
    // settlement action was only looked up for loans whose bill was inactive, so resuming the bill
    // brought the balance and future schedule back and took the undo handle away -- while a second
    // payoff was still refused as "already settled", leaving no way out.
    [Fact]
    public async Task GetLoansAsync_KeepsALoanSettledAfterItsBillIsResumed()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        payment.Active = true;
        context.RecurringPayments.Add(payment);
        context.Loans.Add(NewLoan());
        context.LoanRepaymentActions.Add(NewFullSettlementAction());
        await context.SaveChangesAsync();

        var view = Assert.Single(await new LoanService(context).GetLoansAsync());

        Assert.Equal(0m, view.Replay.OutstandingBalance);
        Assert.Equal(new DateOnly(2026, 3, 1), view.Replay.PayoffDate);
        Assert.Empty(view.Replay.FutureSchedule);
        Assert.Equal("repay-settle-one", view.SettlementActionId);
        Assert.Equal("settlement-payment", view.SettlementTransactionId);
    }

    [Fact]
    public async Task UpdateLoanAsync_KeepsTheBillClosedWhileAFullSettlementStands()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = NewPayment();
        payment.Active = false;
        payment.EndDate = "2026-03-01";
        context.RecurringPayments.Add(payment);
        context.Loans.Add(NewLoan());
        context.LoanRepaymentActions.Add(NewFullSettlementAction());
        await context.SaveChangesAsync();

        var edited = NewLoan();
        edited.TermPeriods = 12;
        var result = await new LoanService(context).UpdateLoanAsync(edited.Id, edited);

        Assert.Equal(LoanMutationStatus.Conflict, result.Status);
        Assert.Equal("2026-03-01", payment.EndDate);
        Assert.False(payment.Active);
    }

    [Fact]
    public async Task DeleteLoanAsync_RefusesWhileAFullSettlementStands()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        context.LoanRepaymentActions.Add(NewFullSettlementAction());
        await context.SaveChangesAsync();

        var status = (await new LoanService(context).DeleteLoanAsync("loan-one")).Status;

        Assert.Equal(LoanMutationStatus.SettlementStanding, status);
        Assert.NotNull(await context.Loans.FindAsync("loan-one"));
    }

    // Advance-cycle rows are only an undo handle for a loan that still exists. Left behind they are
    // unreachable, and they keep the one-payoff-per-loan index populated for an id nothing owns.
    [Fact]
    public async Task DeleteLoanAsync_RemovesTheLoansRepaymentActionRows()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        context.LoanRepaymentActions.Add(new LoanRepaymentAction
        {
            Id = "repay-advance-one",
            UserId = TestHelpers.DefaultUserId,
            LoanId = "loan-one",
            RecurringPaymentId = "bill-loan",
            Kind = LoanRepaymentActionKind.AdvanceCycles,
            EffectiveDate = new DateOnly(2026, 2, 1)
        });
        await context.SaveChangesAsync();

        var status = (await new LoanService(context).DeleteLoanAsync("loan-one")).Status;

        Assert.Equal(LoanMutationStatus.Success, status);
        Assert.Empty(context.LoanRepaymentActions);
    }

    [Fact]
    public async Task UpdateLoanAsync_LeavesWhatAnotherDeviceChangedMeanwhile()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();
        // The rate was refinanced on the web after the phone last looked.
        var refinanced = NewLoan();
        refinanced.AnnualRatePercent = 4.5m;
        refinanced.TermPeriods = 24;
        await new LoanService(context).UpdateLoanAsync("loan-one", refinanced);
        var renamed = NewLoan();
        renamed.Name = "Car loan";

        var result = await new LoanService(context).UpdateLoanAsync("loan-one", renamed, seen: NewLoan());

        Assert.Equal(LoanMutationStatus.Success, result.Status);
        var saved = await context.Loans.AsNoTracking().SingleAsync();
        Assert.Equal("Car loan", saved.Name);
        Assert.Equal(4.5m, saved.AnnualRatePercent);
        Assert.Equal(24, saved.TermPeriods);
        Assert.Equal("2027-12-01", (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
    }

    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, null, "2026-10-01")]
    [InlineData(true, "2028-01-01", "2028-01-01")]
    public async Task UndoingAnAddedLoan_TakesItsEndOffTheBill(bool undo, string? endSetSince, string? expectedEnd)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.RecurringPayments.Add(NewPayment());
        await context.SaveChangesAsync();
        var service = new LoanService(context);
        Assert.Equal(LoanMutationStatus.Success, (await service.CreateLoanAsync(NewLoan())).Status);
        var bill = await context.RecurringPayments.SingleAsync();
        Assert.Equal("2026-10-01", bill.EndDate);
        if (endSetSince is not null) bill.EndDate = endSetSince;
        await context.SaveChangesAsync();

        var result = await service.DeleteLoanAsync("loan-one", reopenBill: undo);

        Assert.Equal("Test loan", result.View!.Loan.Name);
        Assert.Equal(expectedEnd, (await context.RecurringPayments.AsNoTracking().SingleAsync()).EndDate);
    }

    [Fact]
    public async Task UndoingAMoveToAnotherBill_TakesTheLoansEndOffThatBill()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var first = NewPayment();
        first.EndDate = "2026-10-01";
        var second = NewPayment();
        second.Id = "bill-other";
        context.RecurringPayments.AddRange(first, second);
        context.Loans.Add(NewLoan());
        await context.SaveChangesAsync();
        var moved = NewLoan();
        moved.RecurringPaymentId = "bill-other";
        var service = new LoanService(context);
        await service.UpdateLoanAsync("loan-one", moved);
        Assert.Equal("2026-10-01", (await context.RecurringPayments.AsNoTracking().SingleAsync(bill => bill.Id == "bill-other")).EndDate);
        var seen = NewLoan();
        seen.RecurringPaymentId = "bill-other";

        await service.UpdateLoanAsync("loan-one", NewLoan(), seen: seen, reopenBill: true);

        Assert.Null((await context.RecurringPayments.AsNoTracking().SingleAsync(bill => bill.Id == "bill-other")).EndDate);
        Assert.Equal("2026-10-01", (await context.RecurringPayments.AsNoTracking().SingleAsync(bill => bill.Id == "bill-loan")).EndDate);
    }

    [Theory]
    [InlineData(6, 2997.75, 3000.44)]
    [InlineData(4, 2387.08, 2384.68)]
    public async Task Mortgage_FinalBillAndAll360HistoryRowsAgree(decimal rate, decimal regular, decimal final)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var bill = NewPayment();
        bill.Amount = -regular;
        bill.EndDate = "2055-12-01";
        bill.OccurrenceTrackingStartDate = new DateOnly(2026, 1, 1);
        var loan = NewLoan();
        loan.OpeningPrincipal = 500000m;
        loan.AnnualRatePercent = rate;
        loan.TermPeriods = 360;
        context.AddRange(bill, loan);
        var ledger = new RecurringOccurrenceLedgerService(context, new RecurringOccurrenceService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance), FinancialClock.Utc);
        for (var i = 0; i < 360; i++)
        {
            var date = loan.TrackingStartDate.AddMonths(i);
            if (i == 359)
            {
                await context.SaveChangesAsync();
                var row = Assert.Single(await ledger.GetRangeAsync([bill], date, date));
                Assert.Equal(final, row.ScheduledAmount);
            }
            context.Transactions.Add(new Transaction
            {
                Id = $"mortgage-{i}", Date = date.ToDateTime(TimeOnly.MinValue),
                PostedAt = date.ToDateTime(TimeOnly.MinValue), Description = bill.Name,
                Category = "Bills", LedgerCategory = "Essentials", Amount = -(i == 359 ? final : regular),
                RecurringPaymentId = bill.Id, RecurringOccurrenceDate = date
            });
        }
        await context.SaveChangesAsync();
        var history = Assert.Single(await new LoanService(context).GetLoansAsync()).Replay;
        Assert.Equal(360, history.Payments.Count);
        Assert.Equal(0m, history.OutstandingBalance);
        Assert.Empty(history.FutureSchedule);
    }

    private static LoanRepaymentAction NewFullSettlementAction() => new()
    {
        Id = "repay-settle-one",
        UserId = TestHelpers.DefaultUserId,
        LoanId = "loan-one",
        RecurringPaymentId = "bill-loan",
        Kind = LoanRepaymentActionKind.FullSettlement,
        LenderQuoteAmount = 900m,
        TransactionIds = "settlement-payment",
        EffectiveDate = new DateOnly(2026, 3, 1)
    };

    private static RecurringPayment NewPayment() => new()
    {
        Id = "bill-loan",
        Name = "Loan bill",
        Amount = -100m,
        Frequency = "Monthly",
        Category = "Bills",
        LedgerCategory = "Essentials",
        DueDate = 1,
        StartDate = "2026-01-01",
        Active = true
    };

    private static Loan NewLoan() => new()
    {
        Id = "loan-one",
        Name = "Test loan",
        RecurringPaymentId = "bill-loan",
        OpeningPrincipal = 1000m,
        TrackingStartDate = new DateOnly(2026, 1, 1),
        AnnualRatePercent = 0m,
        TermPeriods = 10,
        InterestMethod = LoanInterestMethod.ReducingBalance,
        ScheduleFrequency = "Monthly",
        ScheduleDueDay = 1,
        ScheduleStartDate = new DateOnly(2026, 1, 1),
        ScheduleStatus = LoanScheduleStatus.Complete
    };
}
