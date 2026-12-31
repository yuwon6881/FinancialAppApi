using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public sealed partial class RecurringOccurrenceLedgerService
{
    // Bound generation only. Persisted arrears remain actionable until resolved.
    private const int PendingDueLookbackMonths = 24;
    private readonly AppDbContext _context;
    private readonly RecurringOccurrenceService _dates;
    private readonly FinancialClock _clock;

    // Occurrences this service has already read or Added, keyed by their natural key. Two
    // things depend on it. Materialising a range used to cost one lookup per date, which put
    // an N+1 on /api/bootstrap for every tracked bill. And a lookup issued against the store
    // cannot see a row that is Added but not yet saved, so the backfill's inserts were
    // invisible to the materialiser, which then Added a second entity under the same
    // deterministic `occ-{payment}-{date}` key and threw an identity conflict.
    private readonly Dictionary<(string PaymentId, DateOnly Date), RecurringPaymentOccurrence> _known = new();

    // Parent existence is independent of Active: paused payments still own their pending rows.
    // Cache the lookup so one service request performs at most one batched orphan check.
    private readonly Dictionary<string, bool> _paymentExists = new();
    // Ranges already loaded in full, so a miss inside one is proof of absence rather than a
    // reason to ask the database again. A null payment id means the range was loaded for
    // every payment.
    private readonly List<(string? PaymentId, DateOnly Start, DateOnly End)> _loaded = new();

    public RecurringOccurrenceLedgerService(
        AppDbContext context,
        RecurringOccurrenceService dates,
        FinancialClock? clock = null)
    {
        _context = context;
        _dates = dates;
        _clock = clock ?? FinancialClock.Utc;
    }

    // `knownTransactions` is any set the caller has already loaded that covers this range.
    // The bootstrap snapshot reads exactly these rows a moment earlier, so handing them over
    // keeps the backfill from re-scanning the ledger on every cold start and post-drain
    // refresh.
    public async Task<List<RecurringPaymentOccurrence>> GetRangeAsync(
        IReadOnlyCollection<RecurringPayment> activePayments,
        DateOnly start,
        DateOnly end,
        IReadOnlyCollection<Transaction>? knownTransactions = null,
        CancellationToken cancellationToken = default)
    {
        await LoadRangeAsync(paymentId: null, start, end, cancellationToken);
        await BackfillTaggedTransactionsAsync(activePayments, knownTransactions, start, end, cancellationToken);
        foreach (var payment in activePayments.Where(payment => payment.Active))
        {
            EnsureRange(payment, start, end);
        }
        await AlignMaturityAsync(activePayments, cancellationToken);
        await SaveIfChangedAsync(cancellationToken);

        var occurrences = _known.Values.Where(occurrence =>
            occurrence.OccurrenceDate >= start && occurrence.OccurrenceDate <= end).ToList();
        occurrences = await DropOrphanedPendingAsync(
            occurrences,
            activePayments.Select(payment => payment.Id).ToHashSet(StringComparer.Ordinal),
            cancellationToken);
        return Ordered(occurrences);
    }

    public async Task<List<RecurringPaymentOccurrence>> GetPendingDueAsync(
        IReadOnlyCollection<RecurringPayment> activePayments,
        CancellationToken cancellationToken = default)
    {
        var today = _clock.Today;
        var active = activePayments.Where(payment => payment.Active).ToList();
        if (active.Count == 0) return new List<RecurringPaymentOccurrence>();

        var activeIds = active.Select(payment => payment.Id).ToHashSet(StringComparer.Ordinal);
        var windowStart = today.AddMonths(-PendingDueLookbackMonths);
        var earliest = active.Min(payment => Later(TrackingStart(payment), windowStart));
        // Load the generation window and older arrears together. Only the recent range
        // is complete, so a missing older row must still be looked up normally.
        var dueRows = await _context.RecurringPaymentOccurrences.Where(o =>
            activeIds.Contains(o.RecurringPaymentId) && o.OccurrenceDate <= today &&
            (o.OccurrenceDate >= earliest || o.Status == RecurringOccurrenceStatus.Pending ||
             o.Status == RecurringOccurrenceStatus.PartiallyPaid)).ToListAsync(cancellationToken);
        foreach (var row in dueRows) Remember(row);
        foreach (var id in activeIds) _loaded.Add((id, earliest, today));
        var invented = false;
        foreach (var payment in active)
        {
            invented |= EnsureRange(payment, Later(TrackingStart(payment), windowStart), today);
        }
        // Only a call that actually invented pending rows can have invented one that a tagged
        // settlement already answers -- a bill paid early for a later cycle, say. Reconciling
        // then costs one scan the first time a bill is materialised; in steady state nothing is
        // created and the dashboard pays nothing. Skipping it would persist that row as pending
        // and go on nagging about a bill the user has already paid.
        if (invented)
        {
            var tagged = await LoadTaggedTransactionsAsync(earliest, today, cancellationToken, activeIds);
            await BackfillTaggedTransactionsAsync(active, tagged, earliest, today, cancellationToken);
        }
        await AlignMaturityAsync(active, cancellationToken);
        await SaveIfChangedAsync(cancellationToken);

        var occurrences = _known.Values.Where(occurrence =>
            activeIds.Contains(occurrence.RecurringPaymentId)
            && RecurringOccurrenceStatus.IsUnresolved(occurrence.Status)
            && occurrence.OccurrenceDate <= today).ToList();
        occurrences = await DropOrphanedPendingAsync(
            occurrences,
            activeIds,
            cancellationToken);
        return Ordered(occurrences);
    }

    private static DateOnly Later(DateOnly left, DateOnly right) => left > right ? left : right;

    // Pending/PartiallyPaid rows are only commitments while their parent exists. Paid and
    // discarded rows are settled history and deliberately survive deletion of the template.
    private async Task<List<RecurringPaymentOccurrence>> DropOrphanedPendingAsync(
        List<RecurringPaymentOccurrence> occurrences,
        IReadOnlyCollection<string> knownExistingIds,
        CancellationToken cancellationToken)
    {
        var candidateIds = occurrences
            .Where(occurrence => RecurringOccurrenceStatus.IsUnresolved(occurrence.Status)
                && !knownExistingIds.Contains(occurrence.RecurringPaymentId)
                && !_paymentExists.ContainsKey(occurrence.RecurringPaymentId))
            .Select(occurrence => occurrence.RecurringPaymentId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (candidateIds.Count > 0)
        {
            var existingIds = (await _context.RecurringPayments
                    .AsNoTracking()
                    .Where(payment => candidateIds.Contains(payment.Id))
                    .Select(payment => payment.Id)
                    .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var id in candidateIds)
            {
                _paymentExists[id] = existingIds.Contains(id);
            }
        }
        return occurrences.Where(occurrence =>
            !RecurringOccurrenceStatus.IsUnresolved(occurrence.Status)
            || knownExistingIds.Contains(occurrence.RecurringPaymentId)
            || _paymentExists.GetValueOrDefault(occurrence.RecurringPaymentId, true)).ToList();
    }

    private static List<RecurringPaymentOccurrence> Ordered(IEnumerable<RecurringPaymentOccurrence> occurrences) =>
        occurrences
            .OrderBy(occurrence => occurrence.OccurrenceDate)
            .ThenBy(occurrence => occurrence.Id, StringComparer.Ordinal)
            .ToList();

    private async Task SaveIfChangedAsync(CancellationToken cancellationToken)
    {
        if (_context.ChangeTracker.HasChanges())
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<RecurringPaymentOccurrence?> GetNextPendingAsync(
        RecurringPayment payment,
        DateOnly from,
        bool includeFrom,
        CancellationToken cancellationToken = default)
    {
        var rows = await FindNextPendingAsync([payment], from, includeFrom, cancellationToken);
        return rows.GetValueOrDefault(payment.Id);
    }

    public async Task<Dictionary<string, RecurringPaymentOccurrence>> GetNextPendingAsync(
        IReadOnlyCollection<RecurringPayment> payments,
        DateOnly from,
        bool includeFrom,
        CancellationToken cancellationToken = default)
    {
        return await FindNextPendingAsync(payments.Where(payment => payment.Active).ToList(), from, includeFrom, cancellationToken);
    }

    private async Task<Dictionary<string, RecurringPaymentOccurrence>> FindNextPendingAsync(
        List<RecurringPayment> active, DateOnly from, bool includeFrom, CancellationToken cancellationToken)
    {
        if (active.Count == 0) return [];

        var firstCursor = includeFrom ? from : from.AddDays(1);
        var ids = active.Select(payment => payment.Id).ToList();
        foreach (var occurrence in await _context.RecurringPaymentOccurrences
                     .Where(occurrence => ids.Contains(occurrence.RecurringPaymentId)
                         && occurrence.OccurrenceDate >= firstCursor)
                     .ToListAsync(cancellationToken))
        {
            Remember(occurrence);
        }
        foreach (var payment in active) _loaded.Add((payment.Id, firstCursor, DateOnly.MaxValue));

        // A date can be open off the current schedule: part paid, or paid early and then undone,
        // before the bill's day moved. It is still owed on its own day, before anything after it.
        var openRows = _known.Values
            .Where(row => row.OccurrenceDate >= firstCursor && RecurringOccurrenceStatus.IsUnresolved(row.Status))
            .GroupBy(row => row.RecurringPaymentId)
            .ToDictionary(group => group.Key, group => group.MinBy(row => row.OccurrenceDate)!, StringComparer.Ordinal);

        var result = new Dictionary<string, RecurringPaymentOccurrence>(active.Count);
        foreach (var payment in active)
        {
            var cursor = firstCursor < TrackingStart(payment) ? TrackingStart(payment) : firstCursor;
            while (cursor < DateOnly.MaxValue)
            {
                var date = _dates.GetNextOccurrenceOnOrAfter(payment, cursor);
                if (openRows.TryGetValue(payment.Id, out var open) && (date == null || open.OccurrenceDate <= date))
                {
                    result[payment.Id] = open;
                    break;
                }
                if (date == null) break;
                var key = (payment.Id, date.Value);
                var occurrence = _known.TryGetValue(key, out var known)
                    ? known
                    : Materialize(payment, date.Value);
                if (RecurringOccurrenceStatus.IsUnresolved(occurrence.Status))
                {
                    result[payment.Id] = occurrence;
                    break;
                }
                cursor = date.Value.AddDays(1);
            }
        }
        await AlignMaturityAsync(active, cancellationToken);
        await SaveIfChangedAsync(cancellationToken);
        return result;
    }

    // How long a change can wait on a device and still count from the day it was made. Past that the
    // device's clock is likelier to be wrong than the change is to be that old.
    private const int LongestWaitToBeSentDays = 60;

    // The day a change to a bill counts from: the day it was made, which is before today when it
    // waited on a device with no connection. A bill that came due in between then follows the change
    // instead of being skipped or kept on the old terms.
    public DateOnly ChangeDay(DateOnly? madeOn)
    {
        var today = _clock.Today;
        return madeOn is { } day && day < today && day >= today.AddDays(-LongestWaitToBeSentDays) ? day : today;
    }

    // Answers with the day the change counted from. Once the bill's new details are in place, a caller
    // that keeps the bill running also calls AskForOpenMonths.
    public async Task<DateOnly> PreserveThroughTodayAndResetFutureAsync(
        RecurringPayment payment,
        bool preserveThroughToday = true,
        CancellationToken cancellationToken = default,
        DateOnly? madeOn = null,
        bool resuming = false,
        MonthsAnswered answered = MonthsAnswered.BySchedule)
    {
        var today = ChangeDay(madeOn);
        var trackingStart = TrackingStart(payment);
        // Never reaches behind a change that arrived first: the days before the current start of
        // tracking were settled by it, or belong to a time the bill was paused.
        var settledThrough = trackingStart > DateOnly.MinValue ? trackingStart.AddDays(-1) : trackingStart;
        if (today < settledThrough) today = settledThrough < _clock.Today ? settledThrough : _clock.Today;
        if (preserveThroughToday)
        {
            await LoadRangeAsync(payment.Id, trackingStart, today, cancellationToken);
            var tagged = await LoadTaggedTransactionsAsync(trackingStart, today, cancellationToken, [payment.Id]);
            await BackfillTaggedTransactionsAsync([payment], tagged, trackingStart, today, cancellationToken);
            EnsureRange(payment, trackingStart, today);
        }

        var from = resuming ? today : today.AddDays(1);
        foreach (var row in await _context.RecurringPaymentOccurrences
                     .Where(row => row.RecurringPaymentId == payment.Id && row.OccurrenceDate >= MonthOf(from))
                     .ToListAsync(cancellationToken))
        {
            Remember(row);
        }
        var rows = _known.Values
            .Where(row => row.RecurringPaymentId == payment.Id && row.OccurrenceDate >= MonthOf(from))
            .ToList();
        bool OnSchedule(RecurringPaymentOccurrence row) =>
            _dates.GetNextOccurrenceOnOrAfter(payment, row.OccurrenceDate) == row.OccurrenceDate;
        // Pending only, deliberately: a future PartiallyPaid row has ledger transactions against it, so
        // dropping it on a schedule edit would orphan real money. It survives on its own snapshot, and
        // the partial-payment guards stop the bill being paused or deleted while it is still open.
        var futurePending = rows
            .Where(row => row.OccurrenceDate > today && row.Status == RecurringOccurrenceStatus.Pending)
            .ToList();
        // One an earlier change left on its old day can't be worked out from the schedule again, so it
        // stays until AskForOpenMonths has a new day for it.
        var keptOnOldDay = futurePending.Where(row => row.OccurrenceDate < trackingStart && !OnSchedule(row)).ToList();
        var replaced = futurePending.Except(keptOnOldDay).ToList();
        _context.RecurringPaymentOccurrences.RemoveRange(replaced);
        // These rows are gone; leaving them in the lookup would hand a deleted entity back to
        // the next caller in this request.
        foreach (var occurrence in replaced)
        {
            _known.Remove((occurrence.RecurringPaymentId, occurrence.OccurrenceDate));
        }

        // Tracking that starts beyond the coming date, right after a month the bill has a date in, was
        // moved there by an earlier change: every date before it answers for its month. Otherwise only
        // dates of the schedule being replaced do, so a date left from another frequency doesn't.
        var answeredAhead = trackingStart > from && trackingStart.Day == 1
            && rows.Any(row => MonthOf(row.OccurrenceDate) == trackingStart.AddMonths(-1));
        bool Answers(RecurringPaymentOccurrence row) =>
            answered != MonthsAnswered.BySchedule ? answered == MonthsAnswered.ByAnyDate
            : row.OccurrenceDate < trackingStart ? answeredAhead
            : OnSchedule(row);
        var change = new ScheduleChange(from, payment.Frequency,
            rows.Except(futurePending).Where(Answers).Select(row => MonthOf(row.OccurrenceDate)).ToHashSet(), keptOnOldDay);
        if (preserveThroughToday && ThisMonthsOpenDate(payment, today, from, rows, replaced) is { } open)
        {
            change = change with { OpenDate = open, HasEarlierDate = await HasEarlierDateAsync(payment, open, cancellationToken) };
        }
        StartAfterAnsweredMonths(payment, change);
        payment.NextDueDate = null;
        return today;
    }

    // scheduleAuthorized is true only when the caller's own schedule vouches for the date (a loan
    // instalment); it then skips the check against the bill's current cadence and tracking window.
    public async Task<RecurringPaymentOccurrence> EnsureOccurrenceAsync(
        RecurringPayment payment,
        DateOnly date,
        CancellationToken cancellationToken = default,
        bool scheduleAuthorized = false)
    {
        var existing = await FindAsync(payment.Id, date, cancellationToken);
        var row = existing ?? Materialize(payment, date, scheduleAuthorized);
        await AlignMaturityAsync([payment], cancellationToken);
        return row;
    }

    public async Task<RecurringPaymentOccurrence?> FindByTransactionAsync(
        Transaction transaction,
        CancellationToken cancellationToken = default)
    {
        if (transaction.RecurringPaymentId == null || transaction.RecurringOccurrenceDate == null) return null;
        return await FindAsync(
            transaction.RecurringPaymentId,
            transaction.RecurringOccurrenceDate.Value,
            cancellationToken);
    }

    private async Task<RecurringPaymentOccurrence?> FindAsync(
        string paymentId,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        if (_known.TryGetValue((paymentId, date), out var known)) return known;
        if (IsLoaded(paymentId, date)) return null;

        var existing = await _context.RecurringPaymentOccurrences.FirstOrDefaultAsync(
            occurrence => occurrence.RecurringPaymentId == paymentId && occurrence.OccurrenceDate == date,
            cancellationToken);
        if (existing != null) Remember(existing);
        return existing;
    }

    private RecurringPaymentOccurrence Materialize(RecurringPayment payment, DateOnly date, bool scheduleAuthorized = false)
    {
        if (!scheduleAuthorized
            && (date < TrackingStart(payment) || _dates.GetNextOccurrenceOnOrAfter(payment, date) != date))
        {
            throw new InvalidOperationException("The selected date is not a tracked occurrence of this recurring payment.");
        }

        var occurrence = Snapshot(payment, date);
        _context.RecurringPaymentOccurrences.Add(occurrence);
        Remember(occurrence);
        return occurrence;
    }

    private void Remember(RecurringPaymentOccurrence occurrence) =>
        _known[(occurrence.RecurringPaymentId, occurrence.OccurrenceDate)] = occurrence;

    private bool IsLoaded(string paymentId, DateOnly date) => _loaded.Any(range =>
        (range.PaymentId == null || range.PaymentId == paymentId)
        && date >= range.Start
        && date <= range.End);

    private Task LoadRangeAsync(string? paymentId, DateOnly start, DateOnly end, CancellationToken cancellationToken) =>
        LoadRangeAsync(paymentId == null ? null : new List<string> { paymentId }, start, end, cancellationToken);

    /// <summary>
    /// Reads every occurrence in a range in one query so the per-date materialisation below
    /// costs no round trips at all. A null <paramref name="paymentIds"/> loads the range for
    /// every payment.
    /// </summary>
    private async Task LoadRangeAsync(
        IReadOnlyCollection<string>? paymentIds,
        DateOnly start,
        DateOnly end,
        CancellationToken cancellationToken)
    {
        if (paymentIds != null && paymentIds.Count == 0) return;
        var outstanding = paymentIds?.Where(id => !(IsLoaded(id, start) && IsLoaded(id, end))).ToList();
        if (outstanding is { Count: 0 }) return;
        if (outstanding == null && IsLoadedForEveryPayment(start, end)) return;

        var query = _context.RecurringPaymentOccurrences
            .Where(occurrence => occurrence.OccurrenceDate >= start && occurrence.OccurrenceDate <= end);
        if (outstanding != null)
        {
            query = query.Where(occurrence => outstanding.Contains(occurrence.RecurringPaymentId));
        }

        foreach (var occurrence in await query.ToListAsync(cancellationToken))
        {
            Remember(occurrence);
        }

        if (outstanding == null)
        {
            _loaded.Add((null, start, end));
        }
        else
        {
            foreach (var id in outstanding) _loaded.Add((id, start, end));
        }
    }

    private bool IsLoadedForEveryPayment(DateOnly start, DateOnly end) => _loaded.Any(range =>
        range.PaymentId == null && start >= range.Start && end <= range.End);

    public static void SettleFromTransaction(
        RecurringPaymentOccurrence occurrence,
        Transaction transaction,
        decimal totalPaidForOccurrence = 0m)
    {
        var discarded = string.Equals(transaction.LedgerCategory, "Discarded", StringComparison.OrdinalIgnoreCase);
        if (discarded)
        {
            occurrence.Status = RecurringOccurrenceStatus.Discarded;
            occurrence.PaidDate = null;
            return;
        }

        var scheduled = occurrence.ScheduledAmount.GetValueOrDefault();
        var paid = totalPaidForOccurrence > 0m ? totalPaidForOccurrence : Math.Abs(transaction.Amount);
        if (scheduled > 0m && paid < scheduled)
        {
            occurrence.Status = RecurringOccurrenceStatus.PartiallyPaid;
            occurrence.PaidDate = null;
        }
        else
        {
            occurrence.Status = RecurringOccurrenceStatus.Paid;
            occurrence.PaidDate = TransactionDate.ToDateOnly(transaction.Date);
        }
    }

    public static void RecomputeOccurrenceStatus(
        RecurringPaymentOccurrence occurrence,
        IReadOnlyCollection<Transaction> transactions)
    {
        if (occurrence.Status == RecurringOccurrenceStatus.SettledByLoanPayoff)
            return;

        var hasDiscarded = transactions.Any(t =>
            t.Amount == 0m && string.Equals(t.LedgerCategory, "Discarded", StringComparison.OrdinalIgnoreCase));
        if (hasDiscarded)
        {
            occurrence.Status = RecurringOccurrenceStatus.Discarded;
            occurrence.PaidDate = null;
            return;
        }

        var activeTxs = transactions.Where(t =>
            !string.Equals(t.LedgerCategory, "Discarded", StringComparison.OrdinalIgnoreCase)).ToList();
        var totalPaid = activeTxs.Sum(t => Math.Abs(t.Amount));
        var scheduled = occurrence.ScheduledAmount.GetValueOrDefault();

        // The >= comparison only means anything with a scheduled amount to compare against. With
        // none, any money at all settles the occurrence — matching SettleFromTransaction, which took
        // that branch already. Treated as "not yet enough" the row became PartiallyPaid with no
        // reachable path to Paid, and partial rows block pausing and deleting the bill.
        if (totalPaid > 0m && (scheduled <= 0m || totalPaid >= scheduled))
        {
            occurrence.Status = RecurringOccurrenceStatus.Paid;
            occurrence.PaidDate = activeTxs.Count > 0
                ? activeTxs.Max(t => (DateOnly?)TransactionDate.ToDateOnly(t.Date))
                : null;
        }
        else if (totalPaid > 0m)
        {
            occurrence.Status = RecurringOccurrenceStatus.PartiallyPaid;
            occurrence.PaidDate = null;
        }
        else
        {
            occurrence.Status = RecurringOccurrenceStatus.Pending;
            occurrence.PaidDate = null;
        }
    }

    // Synchronous by design: the range it walks is preloaded by the caller, so every date is
    // answered from `_known`. Reintroducing a query here reintroduces the N+1.
    /// <returns>True when at least one occurrence was newly materialised.</returns>
    private bool EnsureRange(RecurringPayment payment, DateOnly requestedStart, DateOnly requestedEnd)
    {
        var trackingStart = TrackingStart(payment);
        if (requestedEnd < trackingStart) return false;
        var start = requestedStart < trackingStart
            ? trackingStart
            : requestedStart;
        var cursor = start;
        var materialized = false;
        while (cursor <= requestedEnd)
        {
            var date = _dates.GetNextOccurrenceOnOrAfter(payment, cursor);
            if (date == null || date > requestedEnd) break;
            if (!_known.ContainsKey((payment.Id, date.Value)))
            {
                Materialize(payment, date.Value);
                materialized = true;
            }
            cursor = date.Value.AddDays(1);
        }
        return materialized;
    }

}
