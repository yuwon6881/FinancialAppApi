using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Loans;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public enum UpdateRecurringPaymentStatus
{
    Updated,
    NotFound,
    InvalidCategory,
    InvalidLoanTerm,
    InvalidAccount,
    HasPartialPayments
}

public sealed record UpdateRecurringPaymentResult(
    UpdateRecurringPaymentStatus Status,
    RecurringPayment? Payment = null,
    string? Message = null,
    string? Code = null,
    IReadOnlyList<string>? MissingBuckets = null,
    string? LinkedLoanId = null,
    string? LinkedLoanName = null);

public enum ToggleRecurringPaymentStatus
{
    Updated,
    NotFound,
    InvalidAccount,
    HasPartialPayments
}

public sealed record ToggleRecurringPaymentResult(
    ToggleRecurringPaymentStatus Status,
    RecurringPayment? Payment = null,
    string? Message = null,
    string? Code = null,
    IReadOnlyList<string>? MissingBuckets = null,
    string? LinkedLoanId = null,
    string? LinkedLoanName = null);

public enum UpdateReminderStatus
{
    Updated,
    NotFound,
    InvalidMode,
    InvalidLeadDays
}

public sealed record UpdateReminderResult(
    UpdateReminderStatus Status,
    RecurringPayment? Payment = null,
    string? Message = null);

public enum CreateRecurringPaymentStatus
{
    Created,
    Existing,
    InvalidCategory,
    InvalidAccount
}

public sealed record CreateRecurringPaymentResult(
    CreateRecurringPaymentStatus Status,
    RecurringPayment? Payment = null,
    string? Message = null,
    string? Code = null,
    IReadOnlyList<string>? MissingBuckets = null,
    string? LinkedLoanId = null,
    string? LinkedLoanName = null);

public sealed record RecurringPaymentProjection(
    string Id,
    string Name,
    decimal Amount,
    string Frequency,
    string Category,
    string LedgerCategory,
    string? NextDueDate,
    int DueDate,
    string StartDate,
    bool Active,
    string? EndDate,
    bool ReminderEnabled,
    string ReminderMode,
    int ReminderLeadDays,
    DateOnly OccurrenceTrackingStartDate,
    string PaymentMode,
    string? LinkedLoanId,
    string? LinkedLoanName,
    string AccountId = "",
    string AmountMode = RecurringPaymentAmountMode.Fixed);

public sealed record BillSample(DateOnly Date, decimal Amount);

public enum DeleteRecurringPaymentStatus
{
    Deleted,
    NotFound,
    LinkedToLoan,
    HasPartialPayments
}

public sealed record DeleteRecurringPaymentResult(
    DeleteRecurringPaymentStatus Status,
    string? LoanName = null,
    string? Message = null,
    RecurringPayment? Payment = null);

public class RecurringPaymentService
{
    // The only lead-day windows the client can present, and the same set the database check
    // constraint enforces — keep both lists in sync if this ever changes.
    private static readonly int[] AllowedLeadDays = [1, 2, 3, 7];

    private readonly AppDbContext _context;
    private readonly RecurringOccurrenceLedgerService _occurrences;
    private readonly FinancialClock _clock;
    private readonly IRecurringPaymentMutationLock _paymentLock;

    public RecurringPaymentService(
        AppDbContext context,
        RecurringOccurrenceLedgerService? occurrences = null,
        FinancialClock? clock = null,
        IRecurringPaymentMutationLock? paymentLock = null)
    {
        _context = context;
        _clock = clock ?? FinancialClock.Utc;
        _paymentLock = paymentLock ?? new RecurringPaymentMutationLock(context);
        _occurrences = occurrences ?? new RecurringOccurrenceLedgerService(
            context,
            new RecurringOccurrenceService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RecurringOccurrenceService>.Instance),
            _clock);
    }

    public async Task<ILookup<string, BillSample>> RecentAsync(CancellationToken token)
    {
        var rows = await _context.RecurringPayments.AsNoTracking()
            .Where(p => p.AmountMode != RecurringPaymentAmountMode.Fixed)
            .SelectMany(p => _context.RecurringPaymentOccurrences
                .Where(x => x.RecurringPaymentId == p.Id && x.Status == RecurringOccurrenceStatus.Paid && x.ScheduledAmount > 0)
                .OrderByDescending(x => x.OccurrenceDate).Take(3))
            .Select(x => new { x.RecurringPaymentId, x.OccurrenceDate, x.ScheduledAmount })
            .ToListAsync(token);
        return rows.ToLookup(x => x.RecurringPaymentId,
            x => new BillSample(x.OccurrenceDate, x.ScheduledAmount!.Value));
    }

    public async Task<List<RecurringPaymentProjection>> GetRecurringPaymentsAsync(CancellationToken cancellationToken = default)
    {
        // Read-only: results are mapped to DTOs by the controller and never mutated, so skip
        // change tracking. Recurring payments are inherently bounded (a handful per user), so no
        // pagination is applied here.
        return await (
            from payment in _context.RecurringPayments.AsNoTracking()
            join loan in _context.Loans.AsNoTracking()
                on payment.Id equals loan.RecurringPaymentId into linkedLoans
            from linkedLoan in linkedLoans.DefaultIfEmpty()
            orderby payment.Name, payment.Id
            select new RecurringPaymentProjection(
                payment.Id,
                payment.Name,
                payment.Amount,
                payment.Frequency,
                payment.Category,
                payment.LedgerCategory,
                payment.NextDueDate,
                payment.DueDate,
                payment.StartDate,
                payment.Active,
                payment.EndDate,
                payment.PushReminderEnabled,
                payment.PushReminderMode,
                payment.PushReminderLeadDays,
                payment.OccurrenceTrackingStartDate,
                payment.PaymentMode,
                linkedLoan == null ? null : linkedLoan.Id,
                linkedLoan == null ? null : linkedLoan.Name,
                payment.AccountId, payment.AmountMode))
            .ToListAsync(cancellationToken);
    }

    public async Task<CreateRecurringPaymentResult> CreateRecurringPaymentAsync(
        RecurringPayment payment,
        CancellationToken cancellationToken = default,
        DateOnly? madeOn = null)
    {
        // Idempotency: the offline outbox sends a client-generated id ("rec-...") and may replay
        // the same create on retry (e.g. the write committed but the response was lost during a
        // Cloud Run cold start). Return the existing row instead of inserting a duplicate PK
        // (which would 500) so a lost-response retry resolves as success rather than a false failure.
        if (!string.IsNullOrWhiteSpace(payment.Id))
        {
            var existing = await _context.RecurringPayments.FirstOrDefaultAsync(p => p.Id == payment.Id, cancellationToken);
            if (existing != null)
            {
                var (loanId, loanName) = await LinkedLoanAsync(existing.Id, cancellationToken);
                return new CreateRecurringPaymentResult(
                    CreateRecurringPaymentStatus.Existing, existing, LinkedLoanId: loanId, LinkedLoanName: loanName);
            }
        }

        if (!await CategoryAllowsOutflowAsync(payment.Category, cancellationToken))
        {
            return new CreateRecurringPaymentResult(
                CreateRecurringPaymentStatus.InvalidCategory,
                Message: $"Choose an expense category for '{payment.Name}'.");
        }
        var accountValidation = await ValidateAccountAsync(payment, payment.Active, cancellationToken);
        if (accountValidation is not null)
            return new CreateRecurringPaymentResult(
                CreateRecurringPaymentStatus.InvalidAccount,
                Message: accountValidation.Value.Message,
                Code: accountValidation.Value.Code,
                MissingBuckets: MissingBucketsFor(payment.LedgerCategory));

        if (payment.OccurrenceTrackingStartDate == default)
        {
            var requestedStart = DateOnly.TryParseExact(payment.StartDate, "yyyy-MM-dd", out var start)
                ? start
                : _clock.Today;
            var added = _occurrences.ChangeDay(madeOn);
            payment.OccurrenceTrackingStartDate = requestedStart > added ? requestedStart : added;
            await _occurrences.KeepAnsweredMonthsAsync(payment, added, cancellationToken);
        }
        payment.AccountId = payment.AccountId.Trim();
        _context.RecurringPayments.Add(payment);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same bill can arrive twice at once: a retry after a dropped connection, or two open
            // windows sending one queue. The one that lost the race is already saved.
            _context.ChangeTracker.Clear();
            var saved = await _context.RecurringPayments.FirstOrDefaultAsync(p => p.Id == payment.Id, cancellationToken);
            if (saved == null) throw;
            return new CreateRecurringPaymentResult(CreateRecurringPaymentStatus.Existing, saved);
        }
        return new CreateRecurringPaymentResult(CreateRecurringPaymentStatus.Created, payment);
    }

    public async Task<ToggleRecurringPaymentResult> ToggleActiveAsync(
        string id,
        bool? active = null,
        CancellationToken cancellationToken = default,
        DateOnly? madeOn = null)
    {
        await using var lease = await _paymentLock.AcquireAsync(id, cancellationToken);
        var payment = await _context.RecurringPayments.FindAsync([id], cancellationToken);
        if (payment == null)
        {
            return new ToggleRecurringPaymentResult(ToggleRecurringPaymentStatus.NotFound);
        }

        // Prefer the absolute desired state sent by the client. The offline outbox coalesces
        // multiple toggles into a single op carrying the final {active} value and may replay it
        // on retry, so a relative flip here would drift the persisted state (even-count coalescing
        // or a lost-response retry would land on the wrong value). Fall back to a relative flip only
        // for legacy callers that send no body.
        var desired = active ?? !payment.Active;
        if (desired)
        {
            var accountValidation = await ValidateAccountAsync(payment, requireOpen: true, cancellationToken);
            if (accountValidation is not null)
                return new ToggleRecurringPaymentResult(
                    ToggleRecurringPaymentStatus.InvalidAccount,
                    payment,
                    "The account this bill is paid from is closed or was never chosen. Edit the bill to choose an open one, then resume it.",
                    accountValidation.Value.Code,
                    MissingBucketsFor(payment.LedgerCategory));
        }
        else if (payment.Active)
        {
            var hasPartiallyPaid = await _context.RecurringPaymentOccurrences
                .AnyAsync(o => o.RecurringPaymentId == id && o.Status == RecurringOccurrenceStatus.PartiallyPaid, cancellationToken);
            if (hasPartiallyPaid)
            {
                return new ToggleRecurringPaymentResult(
                    ToggleRecurringPaymentStatus.HasPartialPayments,
                    payment,
                    Message: "Finish or delete the partial payments before pausing this recurring bill.");
            }
        }
        if (payment.Active != desired)
        {
            await _occurrences.PreserveThroughTodayAndResetFutureAsync(
                payment,
                preserveThroughToday: !desired,
                cancellationToken,
                madeOn,
                resuming: desired);
            payment.Active = desired;
            if (desired) _occurrences.AskForOpenMonths(payment);
            await _context.SaveChangesAsync(cancellationToken);
        }

        var (toggledLoanId, toggledLoanName) = await LinkedLoanAsync(payment.Id, cancellationToken);
        return new ToggleRecurringPaymentResult(
            ToggleRecurringPaymentStatus.Updated, payment, LinkedLoanId: toggledLoanId, LinkedLoanName: toggledLoanName);
    }

    public async Task<UpdateRecurringPaymentResult> UpdateRecurringPaymentAsync(
        string id,
        RecurringPayment updated,
        CancellationToken cancellationToken = default,
        RecurringPayment? seen = null,
        DateOnly? madeOn = null)
    {
        await using var lease = await _paymentLock.AcquireAsync(id, cancellationToken);
        var existing = await _context.RecurringPayments.FindAsync([id], cancellationToken);
        if (existing == null)
        {
            return new UpdateRecurringPaymentResult(UpdateRecurringPaymentStatus.NotFound);
        }
        if (seen is not null)
        {
            // The sign of a stored amount is not a contract, so only what it comes to is compared.
            seen.Amount = Math.Sign(updated.Amount) * Math.Abs(seen.Amount);
            EditMerge.KeepChangesMadeElsewhere(updated, seen, existing,
                [nameof(RecurringPayment.Name)],
                [nameof(RecurringPayment.AmountMode), nameof(RecurringPayment.Amount)],
                [nameof(RecurringPayment.Frequency), nameof(RecurringPayment.DueDate), nameof(RecurringPayment.StartDate)],
                [nameof(RecurringPayment.EndDate)],
                [nameof(RecurringPayment.Category)],
                [nameof(RecurringPayment.LedgerCategory), nameof(RecurringPayment.AccountId)],
                [nameof(RecurringPayment.PaymentMode)],
                [nameof(RecurringPayment.Active)]);
        }

        if (!await CategoryAllowsOutflowAsync(updated.Category, cancellationToken))
        {
            return new UpdateRecurringPaymentResult(
                UpdateRecurringPaymentStatus.InvalidCategory,
                Message: $"Choose an expense category for '{updated.Name}'.");
        }
        var accountValidation = await ValidateAccountAsync(updated, updated.Active, cancellationToken);
        if (accountValidation is not null)
            return new UpdateRecurringPaymentResult(
                UpdateRecurringPaymentStatus.InvalidAccount,
                existing,
                accountValidation.Value.Message,
                accountValidation.Value.Code,
                MissingBucketsFor(updated.LedgerCategory));

        if (!updated.Active && existing.Active)
        {
            var hasPartiallyPaid = await _context.RecurringPaymentOccurrences
                .AnyAsync(o => o.RecurringPaymentId == id && o.Status == RecurringOccurrenceStatus.PartiallyPaid, cancellationToken);
            if (hasPartiallyPaid)
            {
                return new UpdateRecurringPaymentResult(
                    UpdateRecurringPaymentStatus.HasPartialPayments,
                    existing,
                    Message: "Finish or delete the partial payments before pausing this recurring bill.");
            }
        }

        var linkedLoan = await _context.Loans
            .FirstOrDefaultAsync(loan => loan.RecurringPaymentId == id, cancellationToken);
        if (linkedLoan != null)
        {
            if (updated.AmountMode != RecurringPaymentAmountMode.Fixed)
                return new UpdateRecurringPaymentResult(UpdateRecurringPaymentStatus.InvalidLoanTerm,
                    Message: "Loan payments follow their repayment schedule.");
            if (!string.IsNullOrWhiteSpace(updated.EndDate))
            {
                if (!DateOnly.TryParseExact(updated.EndDate, "yyyy-MM-dd", out var endDate)
                    || !LoanTermSchedule.TryCountPaymentsThrough(linkedLoan, endDate, out var count))
                {
                    return new UpdateRecurringPaymentResult(
                        UpdateRecurringPaymentStatus.InvalidLoanTerm,
                        Message: "The end date must include between 1 and 360 loan payments.");
                }
                var keepsEnd = updated.EndDate == existing.EndDate;
                var endsWithLoan = keepsEnd && LoanTermSchedule.EndsWithLoan(linkedLoan, existing);
                linkedLoan.TermPeriods = count;
                // An end that follows the loan moves with the bill's day, and any other one still has
                // to reach the last payment it counts.
                if ((!keepsEnd || updated.DueDate != existing.DueDate || updated.StartDate != existing.StartDate)
                    && LoanTermSchedule.TryGetBillEndDate(linkedLoan, updated, out var lastDue)
                    && (endsWithLoan || lastDue > endDate))
                    updated.EndDate = lastDue.ToString("yyyy-MM-dd");
            }
            else if (LoanTermSchedule.TryGetBillEndDate(linkedLoan, updated, out var calculatedEndDate))
            {
                updated.EndDate = calculatedEndDate.ToString("yyyy-MM-dd");
            }
        }

        var wasActive = existing.Active;
        // A loan's bill follows the loan's own schedule, which the day of an edit doesn't move.
        await _occurrences.PreserveThroughTodayAndResetFutureAsync(
            existing,
            preserveThroughToday: wasActive,
            cancellationToken,
            linkedLoan is null ? madeOn : null,
            resuming: !wasActive && updated.Active,
            answered: RecurringOccurrenceLedgerService.AnsweredWhen(existing.Frequency, updated.Frequency));

        existing.Name = updated.Name;
        existing.AmountMode = updated.AmountMode;
        existing.Amount = updated.Amount;
        await VariableBills.RefreshAsync(_context, existing, cancellationToken);
        existing.Frequency = updated.Frequency;
        existing.Category = updated.Category;
        existing.LedgerCategory = updated.LedgerCategory;
        existing.NextDueDate = null;
        existing.DueDate = updated.DueDate;
        existing.StartDate = updated.StartDate;
        existing.EndDate = updated.EndDate;
        existing.Active = updated.Active;
        existing.PaymentMode = updated.PaymentMode;
        existing.AccountId = updated.AccountId.Trim();
        if (existing.Active) _occurrences.AskForOpenMonths(existing);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!await _context.RecurringPayments.AnyAsync(e => e.Id == id, cancellationToken))
            {
                return new UpdateRecurringPaymentResult(UpdateRecurringPaymentStatus.NotFound);
            }

            throw;
        }

        return new UpdateRecurringPaymentResult(
            UpdateRecurringPaymentStatus.Updated,
            existing,
            LinkedLoanId: linkedLoan?.Id,
            LinkedLoanName: linkedLoan?.Name);
    }

    public async Task<DeleteRecurringPaymentResult> DeleteRecurringPaymentAsync(
        string id,
        CancellationToken cancellationToken = default,
        DateOnly? madeOn = null)
    {
        await using var lease = await _paymentLock.AcquireAsync(id, cancellationToken);
        var payment = await _context.RecurringPayments.FindAsync([id], cancellationToken);
        if (payment == null)
        {
            return new DeleteRecurringPaymentResult(DeleteRecurringPaymentStatus.NotFound);
        }

        var linkedLoanName = await _context.Loans
            .AsNoTracking()
            .Where(loan => loan.RecurringPaymentId == id)
            .Select(loan => loan.Name)
            .FirstOrDefaultAsync(cancellationToken);
        if (linkedLoanName != null)
        {
            return new DeleteRecurringPaymentResult(
                DeleteRecurringPaymentStatus.LinkedToLoan,
                linkedLoanName);
        }

        // Checked after the loan link, which is the harder refusal: a loan-linked bill cannot be
        // deleted however its occurrences are resolved, so leading with this one sent the user off to
        // clear partial payments that would not have unblocked anything.
        var hasPartiallyPaid = await _context.RecurringPaymentOccurrences
            .AnyAsync(o => o.RecurringPaymentId == id && o.Status == RecurringOccurrenceStatus.PartiallyPaid, cancellationToken);
        if (hasPartiallyPaid)
        {
            return new DeleteRecurringPaymentResult(
                DeleteRecurringPaymentStatus.HasPartialPayments,
                Message: "Finish or delete the partial payments before deleting this recurring bill.");
        }

        await _occurrences.PreserveThroughTodayAndResetFutureAsync(
            payment, cancellationToken: cancellationToken, madeOn: madeOn);
        _context.RecurringPayments.Remove(payment);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return new DeleteRecurringPaymentResult(DeleteRecurringPaymentStatus.LinkedToLoan);
        }

        return new DeleteRecurringPaymentResult(DeleteRecurringPaymentStatus.Deleted, Payment: payment);
    }

    public async Task<UpdateReminderResult> UpdateReminderAsync(
        string id,
        bool enabled,
        string mode,
        int leadDays,
        CancellationToken cancellationToken = default)
    {
        var payment = await _context.RecurringPayments.FindAsync([id], cancellationToken);
        if (payment == null)
        {
            return new UpdateReminderResult(UpdateReminderStatus.NotFound);
        }

        if (!TryNormalizeReminderMode(mode, out var normalizedMode))
        {
            return new UpdateReminderResult(
                UpdateReminderStatus.InvalidMode,
                Message: "Mode must be Once or Daily.");
        }

        if (!AllowedLeadDays.Contains(leadDays))
        {
            return new UpdateReminderResult(
                UpdateReminderStatus.InvalidLeadDays,
                Message: "Lead days must be one of: " + string.Join(", ", AllowedLeadDays) + ".");
        }

        payment.PushReminderEnabled = enabled;
        payment.PushReminderMode = normalizedMode;
        payment.PushReminderLeadDays = leadDays;
        await _context.SaveChangesAsync(cancellationToken);

        return new UpdateReminderResult(UpdateReminderStatus.Updated, payment);
    }

    internal static bool TryReadReminder(string? mode, int leadDays, out string normalizedMode) =>
        TryNormalizeReminderMode(mode, out normalizedMode) && AllowedLeadDays.Contains(leadDays);

    private static bool TryNormalizeReminderMode(string? value, out string mode)
    {
        if (string.Equals(value, "Once", StringComparison.OrdinalIgnoreCase))
        {
            mode = "Once";
            return true;
        }
        if (string.Equals(value, "Daily", StringComparison.OrdinalIgnoreCase))
        {
            mode = "Daily";
            return true;
        }

        mode = string.Empty;
        return false;
    }

    private async Task<bool> CategoryAllowsOutflowAsync(string category, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        if (TransactionCategoryService.IsReservedName(category))
        {
            return true;
        }

        return await _context.TransactionCategories.AnyAsync(c => c.Name.ToLower() == category.Trim().ToLower()
            && c.Type != CategoryFlowType.Inflow, cancellationToken);
    }

    private async Task<(string Code, string Message)?> ValidateAccountAsync(
        RecurringPayment payment,
        bool requireOpen,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.AccountId))
            return ("ledger_account_required", "Choose an account for this recurring payment.");
        if (!LedgerAccountPlacement.IsBucket(payment.LedgerCategory))
            return ("ledger_account_invalid", "A recurring payment must use one of the four ledger buckets.");

        var account = await _context.LedgerAccounts.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == payment.AccountId.Trim(), cancellationToken);
        if (account is null
            || !account.Bucket.Equals(payment.LedgerCategory.Trim(), StringComparison.OrdinalIgnoreCase)
            || (requireOpen && account.IsArchived))
            return ("ledger_account_invalid", "Choose an open account in the recurring payment's bucket.");
        return null;
    }

    // The write paths answer with the same shape the list projection does, loan link included, so a
    // create/edit/toggle response never reports a loan-linked bill as unlinked. One indexed read on
    // a table with at most a handful of rows per user.
    private async Task<(string? Id, string? Name)> LinkedLoanAsync(string paymentId, CancellationToken cancellationToken)
    {
        var loan = await _context.Loans.AsNoTracking()
            .Where(candidate => candidate.RecurringPaymentId == paymentId)
            .Select(candidate => new { candidate.Id, candidate.Name })
            .FirstOrDefaultAsync(cancellationToken);
        return (loan?.Id, loan?.Name);
    }

    private static IReadOnlyList<string>? MissingBucketsFor(string? ledgerCategory)
    {
        var bucket = LedgerAccountPlacement.BucketOrNull(ledgerCategory);
        return bucket is null ? null : [bucket];
    }
}
