using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Loans;

public enum LoanMutationStatus
{
    Success,
    NotFound,
    IdMismatch,
    Invalid,
    RecurringPaymentNotFound,
    RecurringPaymentAlreadyLinked,
    Conflict,
    SettlementStanding
}

public sealed record LoanResult(
    LoanMutationStatus Status,
    LoanView? View = null,
    string? Message = null);

public sealed record LoanView(
    Loan Loan,
    RecurringPayment? RecurringPayment,
    LoanReplayResult Replay,
    // Set only while a full settlement stands, and it is the handle the client needs to undo it.
    string? SettlementActionId = null,
    string? SettlementTransactionId = null,
    IReadOnlyList<AdvanceRepaymentView>? AdvanceRepayments = null);

public sealed record AdvanceRepaymentView(string Id, DateOnly EffectiveDate, string[] OccurrenceDates);

/// <summary>
/// Stores loan terms and builds the read model by replaying the linked bill's complete settlement
/// history. No balance is persisted: deleting or restoring a ledger row changes the replay only.
/// </summary>
public sealed class LoanService
{
    private readonly AppDbContext _context;
    private readonly RecurringOccurrenceLedgerService _occurrences;
    private readonly IRecurringPaymentMutationLock _paymentLock;

    public LoanService(
        AppDbContext context,
        RecurringOccurrenceLedgerService? occurrences = null,
        FinancialClock? clock = null,
        IRecurringPaymentMutationLock? paymentLock = null)
    {
        _context = context;
        _paymentLock = paymentLock ?? new RecurringPaymentMutationLock(context);
        var resolvedClock = clock ?? FinancialClock.Utc;
        _occurrences = occurrences ?? new RecurringOccurrenceLedgerService(
            context,
            new RecurringOccurrenceService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance),
            resolvedClock);
    }

    public async Task<List<LoanView>> GetLoansAsync(CancellationToken cancellationToken = default)
    {
        var loans = await _context.Loans
            .AsNoTracking()
            .OrderBy(loan => loan.Name)
            .ThenBy(loan => loan.Id)
            .ToListAsync(cancellationToken);
        return await BuildViewsAsync(loans, previewScheduleLength: 6, cancellationToken);
    }

    public async Task<LoanView?> GetLoanAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var loan = await _context.Loans
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (loan == null) return null;
        return (await BuildViewsAsync([loan], previewScheduleLength: null, cancellationToken)).Single();
    }

    /// <summary>The loans behind these bills, each with its whole future schedule, keyed by bill.</summary>
    public async Task<IReadOnlyDictionary<string, LoanView>> GetLoansForBillsAsync(
        IReadOnlyCollection<string> paymentIds,
        CancellationToken cancellationToken = default)
    {
        if (paymentIds.Count == 0) return new Dictionary<string, LoanView>(StringComparer.Ordinal);
        var loans = await _context.Loans
            .AsNoTracking()
            .Where(loan => paymentIds.Contains(loan.RecurringPaymentId))
            .OrderBy(loan => loan.Id)
            .ToListAsync(cancellationToken);
        if (loans.Count == 0) return new Dictionary<string, LoanView>(StringComparer.Ordinal);
        return (await BuildViewsAsync(loans, previewScheduleLength: null, cancellationToken))
            .GroupBy(view => view.Loan.RecurringPaymentId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    public async Task<LoanResult> CreateLoanAsync(
        Loan loan,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(loan.Id))
            return Invalid("A loan ID is required.");

        var existing = await _context.Loans
            .FirstOrDefaultAsync(candidate => candidate.Id == loan.Id, cancellationToken);
        if (existing != null)
        {
            var existingView = await GetLoanAsync(existing.Id, cancellationToken);
            return new LoanResult(LoanMutationStatus.Success, existingView);
        }

        var validation = Validate(loan, validateTerm: false);
        if (validation != null) return validation;

        var paymentStatus = await ValidateRecurringPaymentLinkAsync(
            loan.RecurringPaymentId,
            loan.Id,
            cancellationToken);
        if (paymentStatus != null) return paymentStatus;

        var payment = await _context.RecurringPayments
            .FirstAsync(candidate => candidate.Id == loan.RecurringPaymentId, cancellationToken);
        CaptureScheduleSnapshot(loan, payment);
        var termStatus = await SynchronizeNewLinkTermAsync(loan, payment, cancellationToken);
        if (termStatus != null) return termStatus;
        validation = Validate(loan);
        if (validation != null) return validation;

        _context.Loans.Add(loan);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The same add sent twice, when its first answer was lost on the way back.
            _context.ChangeTracker.Clear();
            if (await GetLoanAsync(loan.Id, cancellationToken) is { } sentTwice)
                return new LoanResult(LoanMutationStatus.Success, sentTwice);
            return new LoanResult(
                LoanMutationStatus.Conflict,
                Message: "This loan could not be saved because its bill is already linked to another loan.");
        }

        return new LoanResult(
            LoanMutationStatus.Success,
            await GetLoanAsync(loan.Id, cancellationToken));
    }

    /// <summary>
    /// Saves an edit. What it left as it was in <paramref name="seen"/>, the loan as the device had it,
    /// is taken from the loan as it is now. Linking a loan gives an open-ended bill the loan's last
    /// payment as its end, so an Undo that moves the loan off a bill passes <paramref name="reopenBill"/>
    /// to take that end away again.
    /// </summary>
    public async Task<LoanResult> UpdateLoanAsync(
        string id,
        Loan updated,
        CancellationToken cancellationToken = default,
        Loan? seen = null,
        bool reopenBill = false)
    {
        if (!string.Equals(id, updated.Id, StringComparison.Ordinal))
            return new LoanResult(LoanMutationStatus.IdMismatch, Message: "ID mismatch.");

        var linkedPaymentId = await _context.Loans.AsNoTracking()
            .Where(candidate => candidate.Id == id)
            .Select(candidate => candidate.RecurringPaymentId)
            .FirstOrDefaultAsync(cancellationToken);
        if (linkedPaymentId == null) return new LoanResult(LoanMutationStatus.NotFound);

        await using var lease = await _paymentLock.AcquireAsync(linkedPaymentId, cancellationToken);
        var loan = await _context.Loans
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (loan == null) return new LoanResult(LoanMutationStatus.NotFound);
        if (loan.RecurringPaymentId != linkedPaymentId)
            return new LoanResult(LoanMutationStatus.Conflict, Message: "The linked bill changed. Refresh this loan before editing.");

        if (await _context.LoanRepaymentActions.AnyAsync(action => action.LoanId == id
            && action.Kind == LoanRepaymentActionKind.FullSettlement, cancellationToken))
        {
            return new LoanResult(LoanMutationStatus.Conflict, Message: "Undo the full settlement before editing this loan.");
        }

        if (seen != null)
        {
            EditMerge.KeepChangesMadeElsewhere(updated, seen, loan,
                [nameof(Loan.Name)],
                [nameof(Loan.RecurringPaymentId)],
                [nameof(Loan.OpeningPrincipal), nameof(Loan.TrackingStartDate)],
                [nameof(Loan.AnnualRatePercent), nameof(Loan.RateBasis)],
                [nameof(Loan.TermPeriods)],
                [nameof(Loan.InterestMethod)]);
        }

        var linkChanged = !string.Equals(updated.RecurringPaymentId, loan.RecurringPaymentId, StringComparison.Ordinal);
        var termChanged = updated.TermPeriods != loan.TermPeriods || updated.TrackingStartDate != loan.TrackingStartDate;

        var validation = Validate(updated, validateTerm: !linkChanged);
        if (validation != null) return validation;

        var paymentStatus = await ValidateRecurringPaymentLinkAsync(
            updated.RecurringPaymentId,
            id,
            cancellationToken,
            allowMissingExistingLink: !linkChanged);
        if (paymentStatus != null) return paymentStatus;

        if (linkChanged && reopenBill) await ReopenBillAsync(loan, cancellationToken);

        loan.Name = updated.Name.Trim();
        loan.OpeningPrincipal = updated.OpeningPrincipal;
        loan.TrackingStartDate = updated.TrackingStartDate;
        loan.AnnualRatePercent = updated.AnnualRatePercent;
        loan.RateBasis = updated.RateBasis;
        loan.TermPeriods = updated.TermPeriods;
        loan.InterestMethod = updated.InterestMethod;

        RecurringPayment? payment = null;
        if (linkChanged)
        {
            payment = await _context.RecurringPayments
                .FirstAsync(candidate => candidate.Id == updated.RecurringPaymentId, cancellationToken);
            loan.RecurringPaymentId = updated.RecurringPaymentId;
            CaptureScheduleSnapshot(loan, payment);
            var termStatus = await SynchronizeNewLinkTermAsync(loan, payment, cancellationToken);
            if (termStatus != null) return termStatus;
            validation = Validate(loan);
            if (validation != null) return validation;
        }
        else
        {
            payment = await _context.RecurringPayments
                .FirstOrDefaultAsync(candidate => candidate.Id == loan.RecurringPaymentId, cancellationToken);
            if (payment != null
                && (termChanged || string.IsNullOrWhiteSpace(payment.EndDate))
                && LoanTermSchedule.TryGetBillEndDate(loan, payment, out var endDate))
            {
                var serializedEndDate = endDate.ToString("yyyy-MM-dd");
                if (!string.Equals(payment.EndDate, serializedEndDate, StringComparison.Ordinal))
                {
                    await _occurrences.PreserveThroughTodayAndResetFutureAsync(
                        payment,
                        cancellationToken: cancellationToken);
                    payment.EndDate = serializedEndDate;
                    if (payment.Active) _occurrences.AskForOpenMonths(payment);
                }
            }
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return new LoanResult(
                LoanMutationStatus.Conflict,
                Message: "This loan could not be saved because its bill is already linked to another loan.");
        }

        return new LoanResult(
            LoanMutationStatus.Success,
            await GetLoanAsync(id, cancellationToken));
    }

    /// <summary>
    /// Deletes a loan and answers with it, so an Undo restores what was there. The bill keeps the end
    /// the loan gave it, unless this is itself the Undo of adding the loan (<paramref name="reopenBill"/>).
    /// </summary>
    public async Task<LoanResult> DeleteLoanAsync(
        string id,
        CancellationToken cancellationToken = default,
        bool reopenBill = false)
    {
        var view = await GetLoanAsync(id, cancellationToken);
        if (view == null) return new LoanResult(LoanMutationStatus.NotFound);
        await using var lease = await _paymentLock.AcquireAsync(view.Loan.RecurringPaymentId, cancellationToken);
        var loan = await _context.Loans
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (loan == null) return new LoanResult(LoanMutationStatus.NotFound);

        var repaymentActions = await _context.LoanRepaymentActions
            .Where(action => action.LoanId == id)
            .ToListAsync(cancellationToken);

        // A payoff closed the linked bill and marked its occurrences SettledByLoanPayoff; only this
        // loan's undo can put that back. Deleting it here would leave a bill that is inactive, ended
        // and full of payoff-settled occurrences with nothing left to explain or reverse them, so the
        // user undoes the settlement first and then deletes.
        if (repaymentActions.Any(action => action.Kind == LoanRepaymentActionKind.FullSettlement))
        {
            return new LoanResult(LoanMutationStatus.SettlementStanding);
        }
        if (reopenBill) await ReopenBillAsync(loan, cancellationToken);

        // Advance-cycle rows are undo handles for a loan that is about to stop existing. Their ledger
        // transactions stay — they are real settlements of real occurrences — but the handles cannot
        // be reached again and would keep occupying the one-payoff-per-loan index for a dead id.
        _context.LoanRepaymentActions.RemoveRange(repaymentActions);
        _context.Loans.Remove(loan);
        await _context.SaveChangesAsync(cancellationToken);
        return new LoanResult(LoanMutationStatus.Success, view);
    }

    /// <summary>Takes the loan's end off its bill, unless the bill has been given another one since.</summary>
    private async Task ReopenBillAsync(Loan loan, CancellationToken cancellationToken)
    {
        var bill = await _context.RecurringPayments
            .FirstOrDefaultAsync(candidate => candidate.Id == loan.RecurringPaymentId, cancellationToken);
        if (bill is null || !LoanTermSchedule.EndsWithLoan(loan, bill)) return;
        await _occurrences.PreserveThroughTodayAndResetFutureAsync(bill, cancellationToken: cancellationToken);
        bill.EndDate = null;
        if (bill.Active) _occurrences.AskForOpenMonths(bill);
    }

    private async Task<List<LoanView>> BuildViewsAsync(
        IReadOnlyList<Loan> loans,
        int? previewScheduleLength,
        CancellationToken cancellationToken)
    {
        if (loans.Count == 0) return [];

        var paymentIds = loans
            .Select(loan => loan.RecurringPaymentId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var payments = await _context.RecurringPayments
            .AsNoTracking()
            .Where(payment => paymentIds.Contains(payment.Id))
            .ToDictionaryAsync(payment => payment.Id, cancellationToken);
        var earliestTrackingStart = loans.Min(loan => loan.TrackingStartDate);
        var transactions = await _context.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.RecurringPaymentId != null
                && paymentIds.Contains(transaction.RecurringPaymentId)
                && (transaction.RecurringOccurrenceDate == null
                    || transaction.RecurringOccurrenceDate >= earliestTrackingStart))
            .ToListAsync(cancellationToken);

        // What each occurrence's bill expects, the same figure the bill settles against. One
        // batched read over the same payments and window as the transactions above.
        var scheduledAmounts = (await _context.RecurringPaymentOccurrences
                .AsNoTracking()
                .Where(occurrence => paymentIds.Contains(occurrence.RecurringPaymentId)
                    && occurrence.OccurrenceDate >= earliestTrackingStart
                    && occurrence.ScheduledAmount != null)
                .Select(occurrence => new { occurrence.RecurringPaymentId, occurrence.OccurrenceDate, occurrence.ScheduledAmount })
                .ToListAsync(cancellationToken))
            .ToDictionary(row => (row.RecurringPaymentId, row.OccurrenceDate), row => row.ScheduledAmount!.Value);

        var transactionsByPayment = transactions
            .GroupBy(transaction => transaction.RecurringPaymentId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        // Every loan in the view, not only those whose bill is currently inactive. A payoff sets the
        // bill inactive, but the user can resume it again — and keying the lookup on that flag meant
        // resuming resurrected the balance and future schedule, dropped the undo handle, and left a
        // second payoff refused as "already settled" with nothing to undo. The standing settlement
        // action is the authority; the bill's Active flag is not.
        var loanIds = loans.Select(loan => loan.Id).ToArray();

        var repaymentRows = await _context.LoanRepaymentActions
            .AsNoTracking()
            .Where(action => loanIds.Contains(action.LoanId))
            .OrderBy(action => action.CreatedAt).ThenBy(action => action.Id)
            .Select(action => new { action.LoanId, action.Id, action.Kind, action.EffectiveDate, action.TransactionIds, action.TargetOccurrenceDates })
            .ToListAsync(cancellationToken);

        // Prefer the earliest full settlement even if legacy data contains duplicates.
        var fullSettlementActions = repaymentRows
            .Where(action => action.Kind == LoanRepaymentActionKind.FullSettlement)
            .GroupBy(action => action.LoanId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var advanceRepayments = repaymentRows
            .Where(action => action.Kind == LoanRepaymentActionKind.AdvanceCycles)
            .Reverse()
            .ToLookup(row => row.LoanId, row => new AdvanceRepaymentView(row.Id, row.EffectiveDate,
                row.TargetOccurrenceDates.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

        return loans.Select(loan =>
        {
            var loanTransactions = transactionsByPayment.GetValueOrDefault(loan.RecurringPaymentId) ?? [];
            payments.TryGetValue(loan.RecurringPaymentId, out var payment);
            var inputs = loanTransactions
                .Where(transaction => transaction.RecurringOccurrenceDate != null)
                .Select(transaction => new LoanPaymentInput(
                    transaction.RecurringOccurrenceDate!.Value,
                    transaction.PostedAt,
                    transaction.Amount,
                    string.Equals(transaction.LedgerCategory, "Discarded", StringComparison.OrdinalIgnoreCase),
                    transaction.Id,
                    scheduledAmounts.TryGetValue((loan.RecurringPaymentId, transaction.RecurringOccurrenceDate!.Value), out var scheduled)
                        ? scheduled
                        : payment?.Amount))
                .ToList();

            var hasLegacyHistory = loanTransactions.Any(transaction => transaction.RecurringOccurrenceDate == null);
            if (payment == null || hasLegacyHistory)
            {
                loan.ScheduleStatus = LoanScheduleStatus.Incomplete;
            }
            fullSettlementActions.TryGetValue(loan.Id, out var settlementAction);
            var dates = loanTransactions.ToDictionary(t => t.Id, t => TransactionDate.ToDateOnly(t.Date));
            // A lender quote closes the account. Applying ordinary period interest to it
            // invents a split and can leave a fictitious balance in the last history row.
            var replay = LoanReplay.Replay(loan, inputs.Where(i => settlementAction == null ||
                i.TransactionId != settlementAction.TransactionIds));
            var history = replay.Payments.Select(p => p with
            {
                PaidDate = p.TransactionId is { } id ? dates[id] : null
            }).ToList();
            replay = replay with { Payments = history };
            if (settlementAction != null)
            {
                var payoff = loanTransactions.FirstOrDefault(t => t.Id == settlementAction.TransactionIds);
                if (payoff != null)
                {
                    history.Add(new LoanPaymentSplit(payoff.RecurringOccurrenceDate ?? settlementAction.EffectiveDate,
                        Math.Abs(payoff.Amount), 0m, 0m, replay.OutstandingBalance, 0m, 0m, false,
                        payoff.Id, settlementAction.EffectiveDate, IsSettlement: true));
                }
                replay = replay with
                {
                    OutstandingBalance = 0m,
                    PayoffDate = settlementAction.EffectiveDate,
                    FutureSchedule = []
                };
            }
            else if (previewScheduleLength.HasValue && replay.FutureSchedule.Count > previewScheduleLength.Value)
            {
                replay = replay with
                {
                    FutureSchedule = replay.FutureSchedule.Take(previewScheduleLength.Value).ToList()
                };
            }
            return new LoanView(loan, payment, replay, settlementAction?.Id, settlementAction?.TransactionIds, advanceRepayments[loan.Id].ToArray());
        }).ToList();
    }

    private static void CaptureScheduleSnapshot(Loan loan, RecurringPayment payment)
    {
        loan.ScheduleFrequency = string.Equals(payment.Frequency, "Monthly", StringComparison.OrdinalIgnoreCase)
            ? "Monthly"
            : string.Equals(payment.Frequency, "Annually", StringComparison.OrdinalIgnoreCase)
                ? "Annually"
                : null;
        loan.ScheduleDueDay = payment.DueDate is >= 1 and <= 31
            ? payment.DueDate
            : null;
        loan.ScheduleStartDate = DateOnly.TryParseExact(payment.StartDate, "yyyy-MM-dd", out var start)
            ? start
            : null;
        loan.ScheduleStatus = loan.ScheduleFrequency != null
            && loan.ScheduleDueDay.HasValue
            && loan.ScheduleStartDate.HasValue
            ? LoanScheduleStatus.Complete
            : LoanScheduleStatus.Incomplete;
    }

    private async Task<LoanResult?> ValidateRecurringPaymentLinkAsync(
        string recurringPaymentId,
        string loanId,
        CancellationToken cancellationToken,
        bool allowMissingExistingLink = false)
    {
        var amountMode = await _context.RecurringPayments
            .AsNoTracking()
            .Where(payment => payment.Id == recurringPaymentId)
            .Select(payment => payment.AmountMode)
            .FirstOrDefaultAsync(cancellationToken);
        if (amountMode is null && !allowMissingExistingLink)
        {
            return new LoanResult(
                LoanMutationStatus.RecurringPaymentNotFound,
                Message: "Choose an existing recurring bill for this loan.");
        }
        // A variable bill re-estimates its amount, but the loan replays against that amount.
        if (amountMode is not null && amountMode != RecurringPaymentAmountMode.Fixed)
            return Invalid("Loan payments follow their repayment schedule. Set this bill to a fixed amount first.");

        var linked = await _context.Loans
            .AsNoTracking()
            .AnyAsync(candidate => candidate.Id != loanId
                && candidate.RecurringPaymentId == recurringPaymentId, cancellationToken);
        return linked
            ? new LoanResult(
                LoanMutationStatus.RecurringPaymentAlreadyLinked,
                Message: "That recurring bill is already linked to another loan.")
            : null;
    }

    private static LoanResult? Validate(Loan loan, bool validateTerm = true)
    {
        if (string.IsNullOrWhiteSpace(loan.Name))
            return Invalid("Name is required.");
        if (loan.Name.Trim().Length > FinancialConstants.MaxNameLength)
            return Invalid($"Use a name of up to {FinancialConstants.MaxNameLength} characters.");
        if (string.IsNullOrWhiteSpace(loan.RecurringPaymentId))
            return Invalid("Choose a recurring bill.");
        if (loan.OpeningPrincipal <= 0m)
            return Invalid("Opening principal must be greater than zero.");
        if (loan.OpeningPrincipal > FinancialConstants.MaxMoneyAmount)
            return Invalid($"Opening principal cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.");
        if (loan.TrackingStartDate == default)
            return Invalid("Tracking start date is required.");
        if (loan.AnnualRatePercent is < 0m or > 100m)
            return Invalid("Annual rate must be between 0% and 100%.");
        if (validateTerm && loan.TermPeriods is < 1 or > 360)
            return Invalid("Term must be between 1 and 360 payment periods.");
        if (!LoanInterestMethod.IsKnown(loan.InterestMethod))
            return Invalid("Interest method is not supported.");
        if (!LoanRateBasis.IsKnown(loan.RateBasis))
            return Invalid("Interest rate period is not supported.");
        return null;
    }

    private static LoanResult Invalid(string message) =>
        new(LoanMutationStatus.Invalid, Message: message);

    private async Task<LoanResult?> SynchronizeNewLinkTermAsync(
        Loan loan,
        RecurringPayment payment,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(payment.EndDate))
        {
            if (!DateOnly.TryParseExact(payment.EndDate, "yyyy-MM-dd", out var endDate)
                || !LoanTermSchedule.TryCountPaymentsThrough(loan, endDate, out var count))
            {
                return Invalid("The linked bill end date must include between 1 and 360 loan payments.");
            }
            loan.TermPeriods = count;
            return null;
        }

        if (LoanTermSchedule.TryGetEndDate(loan, out var calculatedEndDate))
        {
            await _occurrences.PreserveThroughTodayAndResetFutureAsync(
                payment,
                cancellationToken: cancellationToken);
            payment.EndDate = calculatedEndDate.ToString("yyyy-MM-dd");
            if (payment.Active) _occurrences.AskForOpenMonths(payment);
        }
        return null;
    }
}
