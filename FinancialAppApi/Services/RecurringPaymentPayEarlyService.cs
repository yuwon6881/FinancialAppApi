using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.SavingsGoals;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace FinancialAppApi.Services;

public enum PayEarlyStatus
{
    Success,
    PaymentNotFound,
    PaymentInactive,
    AutomaticPayment,
    NoUpcomingOccurrence,
    Conflict,
    InvalidAccount
}

public sealed record PayEarlyResult(
    PayEarlyStatus Status,
    Transaction? Transaction = null,
    DateOnly? SettledOccurrenceDate = null,
    DateOnly? NextOccurrenceDate = null,
    string? Message = null,
    string? Code = null,
    IReadOnlyList<string>? MissingBuckets = null);

// Lets a user settle the next future, unpaid occurrence of a recurring payment ahead of its
// due date. The occurrence is always derived server-side from the same recurrence engine used
// everywhere else (RecurringOccurrenceService + CategoryAttributionService cycle math); the
// client never gets to name a date, so it cannot be tricked into double-paying or skipping.
public class RecurringPaymentPayEarlyService
{
    // 5 years of monthly cycles is far more runway than any real recurring payment needs; it
    // just bounds the scan so a misconfigured/expired payment can't loop forever.

    // An auto-deducted bill leaves the account on the bank's schedule, so there is nothing to bring
    // forward: settling it here would post a ledger row for money that is still going to be taken on
    // the real due date. The client hides the button, but this is the check that actually decides.
    private const string AutomaticPaymentMessage =
        "This bill is deducted automatically, so it can't be paid ahead of time.";

    private static PayEarlyResult? RejectIfNotUserPaid(RecurringPayment payment)
    {
        if (payment.PaymentMode != RecurringPaymentMode.AutoDeduct) return null;
        return new PayEarlyResult(PayEarlyStatus.AutomaticPayment, Message: AutomaticPaymentMessage);
    }

    private readonly AppDbContext _context;
    private readonly CycleBalanceService _cycleBalanceService;
    private readonly FinancialClock _financialClock;
    private readonly RecurringOccurrenceLedgerService _occurrenceLedger;
    private readonly IRecurringPaymentMutationLock _paymentLock;
    private readonly ISharedPoolMutationLock _sharedPoolMutationLock;

    public RecurringPaymentPayEarlyService(
        AppDbContext context,
        RecurringOccurrenceService occurrenceService,
        CycleBalanceService cycleBalanceService,
        FinancialClock? financialClock = null,
        RecurringOccurrenceLedgerService? occurrenceLedger = null,
        IRecurringPaymentMutationLock? paymentLock = null,
        ISharedPoolMutationLock? sharedPoolMutationLock = null)
    {
        _context = context;
        _cycleBalanceService = cycleBalanceService;
        _sharedPoolMutationLock = sharedPoolMutationLock ?? new SharedPoolMutationLock(context);
        _financialClock = financialClock ?? FinancialClock.Utc;
        _occurrenceLedger = occurrenceLedger ?? new RecurringOccurrenceLedgerService(context, occurrenceService, _financialClock);
        _paymentLock = paymentLock ?? new RecurringPaymentMutationLock(context);
    }

    public async Task<PayEarlyResult> PayEarlyAsync(
        string recurringPaymentId,
        CancellationToken cancellationToken = default,
        string? clientKey = null,
        string? accountId = null)
    {
        var candidate = await ResolveNextFutureOccurrenceAsync(recurringPaymentId, cancellationToken);
        if (candidate.Result != null)
        {
            return candidate.Result;
        }

        return await PayEarlyAsync(recurringPaymentId, candidate.Occurrence!.Value, cancellationToken, clientKey, accountId: accountId);
    }

    public async Task<PayEarlyResult> PayEarlyAsync(
        string recurringPaymentId,
        DateOnly expectedOccurrenceDate,
        CancellationToken cancellationToken = default,
        string? clientKey = null,
        string? transactionId = null,
        DateTime? postedAt = null,
        string? accountId = null)
    {
        await using var paymentLease = await _paymentLock.AcquireAsync(recurringPaymentId, cancellationToken);
        // Paying a bill early takes money out of its bucket, which can be money a commitment is
        // about to complete with. Waiting for commitment funding and completion means one of them
        // sees the other's result, so the two never spend the same money. The bill's lock comes
        // first and the pool's second, the order every other write takes them in; nothing that
        // holds the pool's lock goes on to take a bill's, so the two can't wait on each other.
        await using var poolLease = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var payment = await _context.RecurringPayments
            .FirstOrDefaultAsync(p => p.Id == recurringPaymentId, cancellationToken);
        if (payment == null)
        {
            return new PayEarlyResult(PayEarlyStatus.PaymentNotFound);
        }
        if (!payment.Active)
        {
            return new PayEarlyResult(PayEarlyStatus.PaymentInactive, Message: "This recurring payment is not active.");
        }
        var automaticRejection = RejectIfNotUserPaid(payment);
        if (automaticRejection != null)
        {
            return automaticRejection;
        }
        var requestedAccountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim();
        if (requestedAccountId is null)
            return new PayEarlyResult(
                PayEarlyStatus.InvalidAccount,
                Message: "Choose the account assigned to this recurring payment.",
                Code: "ledger_account_required",
                MissingBuckets: [payment.LedgerCategory]);

        var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
        var cycleDay = setting?.CycleDay ?? FinancialConstants.DefaultCycleDay;
        var today = _financialClock.Today;

        // The frontend supplies the outbox operation id as a client key. If the response to a
        // successful POST was lost, replaying the queued operation must return the original row
        // rather than attempting to settle a later occurrence. The key is hashed into a bounded,
        // opaque transaction id so arbitrary client input never becomes a database key.
        var resolvedTransactionId = !string.IsNullOrWhiteSpace(transactionId)
            ? transactionId
            : !string.IsNullOrWhiteSpace(clientKey) ? BuildClientTransactionId(clientKey) : null;
        if (resolvedTransactionId != null)
        {
            var existing = await _context.Transactions.FirstOrDefaultAsync(
                transaction => transaction.Id == resolvedTransactionId,
                cancellationToken);
            if (existing != null)
            {
                if (existing.RecurringPaymentId != payment.Id || existing.RecurringOccurrenceDate == null)
                {
                    return new PayEarlyResult(PayEarlyStatus.Conflict, Message: "This pay-early request key was already used.");
                }

                var nextAfterReplay = (await _occurrenceLedger.GetNextPendingAsync(
                    payment, today, includeFrom: false, cancellationToken))?.OccurrenceDate;
                return new PayEarlyResult(
                    PayEarlyStatus.Success,
                    existing,
                    existing.RecurringOccurrenceDate.Value,
                    nextAfterReplay);
            }
        }

        var occurrenceRow = await _occurrenceLedger.GetNextPendingAsync(
            payment, today, includeFrom: false, cancellationToken);
        var occurrence = occurrenceRow?.OccurrenceDate;
        if (occurrence == null)
        {
            return new PayEarlyResult(
                PayEarlyStatus.NoUpcomingOccurrence,
                Message: "No upcoming occurrence was found for this recurring payment.");
        }
        if (occurrence.Value != expectedOccurrenceDate)
        {
            return new PayEarlyResult(
                PayEarlyStatus.Conflict,
                Message: "The selected occurrence is no longer the next unpaid occurrence. Refresh and try again.");
        }

        // Identity is checked against the occurrence's own frozen account so paying one ahead
        // settles it where it was scheduled, while the bucket is checked against the payment's
        // current LedgerCategory because that is what the row below is written with. A bill moved
        // to another bucket therefore fails here rather than writing a leg the attribution rules
        // cannot place. An occurrence with no account of its own falls back to the parent, and a
        // bill that never had one has no identity to preserve -- only the bucket check applies.
        var scheduledAccountId = RecurringOccurrenceAccounts.Scheduled(occurrenceRow!.AccountId, payment.AccountId);
        var candidateIds = new[] { requestedAccountId, scheduledAccountId };
        var accounts = await _context.LedgerAccounts.AsNoTracking()
            .Where(candidate => candidateIds.Contains(candidate.Id))
            .ToListAsync(cancellationToken);
        if (RecurringOccurrenceAccounts.CanStillPay(
                accounts.FirstOrDefault(candidate => candidate.Id == scheduledAccountId), payment.LedgerCategory)
            && !string.Equals(requestedAccountId, scheduledAccountId, StringComparison.Ordinal))
            return new PayEarlyResult(
                PayEarlyStatus.InvalidAccount,
                Message: "The account for this bill changed. Refresh and try again.",
                Code: "ledger_account_invalid",
                MissingBuckets: [payment.LedgerCategory]);
        if (!RecurringOccurrenceAccounts.CanStillPay(
            accounts.FirstOrDefault(candidate => candidate.Id == requestedAccountId), payment.LedgerCategory))
            return new PayEarlyResult(
                PayEarlyStatus.InvalidAccount,
                Message: "Choose an open account in the recurring payment's bucket.",
                Code: "ledger_account_invalid",
                MissingBuckets: [payment.LedgerCategory]);

        // Partial payments dropped the unique index on
        // (UserId, RecurringPaymentId, RecurringOccurrenceDate) that used to make one occurrence hold
        // one transaction, so this is now the only guard rather than a friendly pre-check. It also
        // has to measure rather than merely count: an occurrence carrying a part payment has rows
        // against it but is not settled, and reporting it as "already paid" was both wrong and the
        // opposite of what the user should do next.
        var settledTransactions = await _context.Transactions
            .AsNoTracking()
            .Where(t => t.RecurringPaymentId == payment.Id && t.RecurringOccurrenceDate == occurrence.Value)
            .ToListAsync(cancellationToken);
        var paidSoFar = RecurringOccurrenceAmounts.PaidSoFar(settledTransactions);
        var scheduledForOccurrence = Math.Abs(occurrenceRow?.ScheduledAmount ?? payment.Amount);
        var remainingForOccurrence = RecurringOccurrenceAmounts.Remaining(scheduledForOccurrence, paidSoFar);

        if (occurrenceRow != null && !RecurringOccurrenceStatus.IsUnresolved(occurrenceRow.Status))
        {
            return new PayEarlyResult(PayEarlyStatus.Conflict, Message: "This occurrence has already been reviewed.");
        }
        if (remainingForOccurrence <= 0m)
        {
            return new PayEarlyResult(PayEarlyStatus.Conflict, Message: "This occurrence has already been paid.");
        }

        var transaction = new Transaction
        {
            Id = resolvedTransactionId ?? (string.IsNullOrWhiteSpace(clientKey)
                ? $"tx-payearly-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}"
                : BuildClientTransactionId(clientKey)),
            Date = TransactionDate.FromInputDate(today),
            PostedAt = postedAt?.ToUniversalTime() ?? DateTime.UtcNow,
            Description = payment.Name,
            Category = payment.Category,
            LedgerCategory = payment.LedgerCategory,
            // Recurring templates store a positive cost. Ledger expenses are negative (the
            // normal confirm-payment flow also applies -Abs), so paying early must not credit
            // the selected envelope or disappear from spending/category-watch calculations.
            // What is left on this occurrence, not the template's full price: paying early after a
            // part payment must not charge the whole bill again.
            Amount = -remainingForOccurrence,
            RecurringPaymentId = payment.Id,
            RecurringOccurrenceDate = occurrence.Value,
            AccountId = requestedAccountId,
        };

        _context.Transactions.Add(transaction);
        // The running total, not this one row: without it a top-up payment on a partially paid
        // occurrence was judged against its own amount alone and could never reach Paid.
        RecurringOccurrenceLedgerService.SettleFromTransaction(
            occurrenceRow!, transaction, paidSoFar + remainingForOccurrence);

        try
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                var (affectedYear, affectedMonth) =
                    CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
                await _cycleBalanceService.InvalidateFromAsync(affectedYear, affectedMonth);
                await dbTransaction.CommitAsync(cancellationToken);
            });
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A genuinely concurrent pay-early request committed the same occurrence first.
            return new PayEarlyResult(PayEarlyStatus.Conflict, Message: "This occurrence has already been paid.");
        }

        var nextOccurrence = (await _occurrenceLedger.GetNextPendingAsync(
            payment, today, includeFrom: false, cancellationToken))?.OccurrenceDate;
        return new PayEarlyResult(PayEarlyStatus.Success, transaction, occurrence.Value, nextOccurrence);
    }

    private async Task<(DateOnly? Occurrence, PayEarlyResult? Result)> ResolveNextFutureOccurrenceAsync(
        string recurringPaymentId,
        CancellationToken cancellationToken)
    {
        var payment = await _context.RecurringPayments
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == recurringPaymentId, cancellationToken);
        if (payment == null)
        {
            return (null, new PayEarlyResult(PayEarlyStatus.PaymentNotFound));
        }
        if (!payment.Active)
        {
            return (null, new PayEarlyResult(PayEarlyStatus.PaymentInactive, Message: "This recurring payment is not active."));
        }
        var automaticRejection = RejectIfNotUserPaid(payment);
        if (automaticRejection != null)
        {
            // Checked here as well as in the date-taking overload so the caller gets the real reason
            // rather than whatever the occurrence scan happens to conclude.
            return (null, automaticRejection);
        }

        var occurrence = (await _occurrenceLedger.GetNextPendingAsync(
            payment, _financialClock.Today, includeFrom: false, cancellationToken))?.OccurrenceDate;
        return occurrence == null
            ? (null, new PayEarlyResult(PayEarlyStatus.NoUpcomingOccurrence, Message: "No upcoming occurrence was found for this recurring payment."))
            : (occurrence, null);
    }

    /// <summary>
    /// The next unpaid occurrence for every payment, resolved in two queries rather than three per payment.
    /// </summary>
    /// <remarks>
    /// The list endpoints (and the composite boot payload behind them) need this for every row, and each call there was
    /// re-reading the payment it had already been handed plus the one FinancialSettings row that
    /// cannot differ between them. Twenty bills cost sixty-one round trips; they now cost two.
    /// The scan itself is unchanged — it is the same pure walk over the same settled set.
    /// </remarks>
    public async Task<Dictionary<string, DateOnly>> GetNextUnpaidOccurrencesAsync(
        IReadOnlyList<RecurringPaymentProjection> payments,
        CancellationToken cancellationToken = default) =>
        (await GetNextUnpaidRowsAsync(payments, cancellationToken))
            .ToDictionary(pair => pair.Key, pair => pair.Value.OccurrenceDate, StringComparer.Ordinal);

    internal async Task<Dictionary<string, RecurringPaymentOccurrence>> GetNextUnpaidRowsAsync(
        IReadOnlyList<RecurringPaymentProjection> payments,
        CancellationToken cancellationToken = default)
    {
        // The recurrence engine reads only these five fields, and the list endpoints hold a
        // projection rather than the entity — rehydrating one here keeps a single scan
        // implementation instead of a second overload that could drift from it.
        var active = payments
            .Where(p => p.Active)
            .Select(p => new RecurringPayment
            {
                Id = p.Id,
                Name = p.Name,
                Amount = p.Amount,
                StartDate = p.StartDate,
                EndDate = p.EndDate,
                Frequency = p.Frequency,
                DueDate = p.DueDate,
                Active = p.Active,
                Category = p.Category,
                LedgerCategory = p.LedgerCategory,
            AccountId = p.AccountId,
                PaymentMode = p.PaymentMode,
                OccurrenceTrackingStartDate = p.OccurrenceTrackingStartDate,
            })
            .ToList();
        if (active.Count == 0) return [];

        var today = _financialClock.Today;

        var occurrences = await _occurrenceLedger.GetNextPendingAsync(
            active, today, includeFrom: true, cancellationToken);
        return occurrences;
    }

    /// <summary>What a part paid occurrence has already taken, by bill. Reads nothing when none is part paid.</summary>
    internal async Task<Dictionary<string, decimal>> GetPaidSoFarAsync(
        IEnumerable<RecurringPaymentOccurrence> occurrences,
        CancellationToken cancellationToken = default)
    {
        var partPaid = occurrences.Where(row => row.Status == RecurringOccurrenceStatus.PartiallyPaid)
            .ToDictionary(row => row.RecurringPaymentId, row => row.OccurrenceDate, StringComparer.Ordinal);
        if (partPaid.Count == 0) return [];
        var ids = partPaid.Keys.ToList();
        var dates = partPaid.Values.Distinct().ToList();
        var payments = await _context.Transactions.AsNoTracking()
            .Where(row => row.RecurringPaymentId != null && ids.Contains(row.RecurringPaymentId)
                && row.RecurringOccurrenceDate != null && dates.Contains(row.RecurringOccurrenceDate.Value))
            .ToListAsync(cancellationToken);
        return payments.GroupBy(row => row.RecurringPaymentId!)
            .ToDictionary(
                group => group.Key,
                group => RecurringOccurrenceAmounts.PaidSoFar(group.Where(row => row.RecurringOccurrenceDate == partPaid[group.Key])),
                StringComparer.Ordinal);
    }

    private static string BuildClientTransactionId(string clientKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(clientKey));
        return $"tx-payearly-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }
}
