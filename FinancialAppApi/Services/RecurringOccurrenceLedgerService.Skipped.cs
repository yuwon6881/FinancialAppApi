using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>A skipped bill and the zero-amount ledger row the skip left behind. Deleting that row undoes it.</summary>
internal sealed record SkippedOccurrence(RecurringPaymentOccurrence Occurrence, Transaction Marker);

public sealed partial class RecurringOccurrenceLedgerService
{
    /// <summary>
    /// Due bills skipped since <paramref name="since"/>, latest skip first. Counted from the day of
    /// the skip, because an old bill can be skipped by mistake just as easily as today's.
    /// </summary>
    /// <remarks>
    /// Reads only what <see cref="GetPendingDueAsync"/> already loaded, so call that first. An account
    /// that has skipped nothing pays no query for this.
    /// </remarks>
    internal async Task<List<SkippedOccurrence>> GetRecentlySkippedAsync(
        IReadOnlyCollection<RecurringPayment> activePayments,
        DateOnly since,
        CancellationToken cancellationToken)
    {
        var activeIds = activePayments.Where(payment => payment.Active)
            .Select(payment => payment.Id).ToHashSet(StringComparer.Ordinal);
        var skipped = _known.Values
            .Where(occurrence => occurrence.Status == RecurringOccurrenceStatus.Discarded
                && activeIds.Contains(occurrence.RecurringPaymentId)
                && occurrence.OccurrenceDate <= _clock.Today)
            .ToList();
        if (skipped.Count == 0) return [];

        var paymentIds = skipped.Select(occurrence => occurrence.RecurringPaymentId).Distinct().ToList();
        var sinceDate = TransactionDate.StartOfDate(since);
        var markers = await _context.Transactions.AsNoTracking()
            .Where(transaction => transaction.RecurringPaymentId != null
                && paymentIds.Contains(transaction.RecurringPaymentId)
                && transaction.RecurringOccurrenceDate != null
                && transaction.LedgerCategory == RecurringOccurrenceAmounts.DiscardedLedgerCategory
                && transaction.Date >= sinceDate)
            .ToListAsync(cancellationToken);
        var markerByOccurrence = markers
            .GroupBy(marker => (marker.RecurringPaymentId!, marker.RecurringOccurrenceDate!.Value))
            .ToDictionary(group => group.Key, group => group.MaxBy(marker => marker.PostedAt)!);

        return skipped
            .Where(occurrence => markerByOccurrence.ContainsKey((occurrence.RecurringPaymentId, occurrence.OccurrenceDate)))
            .Select(occurrence => new SkippedOccurrence(
                occurrence, markerByOccurrence[(occurrence.RecurringPaymentId, occurrence.OccurrenceDate)]))
            .OrderByDescending(item => item.Marker.PostedAt)
            .ThenBy(item => item.Occurrence.Id, StringComparer.Ordinal)
            .ToList();
    }
}
