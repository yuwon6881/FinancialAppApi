using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public class RecurringPaymentAlertService
{
    private static readonly string[] Months = FinancialConstants.MonthAbbreviations;

    // How long a skipped bill stays on the review list to be undone from there. Plan keeps offering it
    // on the bill itself after that.
    private const int SkippedBillDays = 30;

    private readonly AppDbContext _context;
    private readonly FinancialClock _financialClock;
    private readonly RecurringOccurrenceLedgerService _occurrenceLedger;

    public RecurringPaymentAlertService(
        AppDbContext context,
        RecurringOccurrenceService occurrenceService,
        FinancialClock? financialClock = null,
        RecurringOccurrenceLedgerService? occurrenceLedger = null)
    {
        _context = context;
        _financialClock = financialClock ?? FinancialClock.Utc;
        _occurrenceLedger = occurrenceLedger ?? new RecurringOccurrenceLedgerService(context, occurrenceService, _financialClock);
    }

    public async Task<List<object>> GetSubscriptionAlertsAsync(
        CancellationToken cancellationToken = default)
    {
        var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
        if (setting == null) return new List<object>();

        // AsNoTracking: this method only reads. It runs on the dashboard request, so the
        // change-tracker snapshot it used to take for every active payment was pure overhead.
        var activeRecurring = await _context.RecurringPayments
            .AsNoTracking()
            .Where(r => r.Active)
            .ToListAsync(cancellationToken);

        return await GetSubscriptionAlertsAsync(setting.CycleDay, activeRecurring, cancellationToken);
    }

    // Overload for callers that already hold the cycle day and the active payments -- the dashboard
    // path loads both into its bootstrap snapshot, and re-reading them here cost /api/bootstrap two
    // round trips on every cold start and every post-drain reconciliation.
    public async Task<List<object>> GetSubscriptionAlertsAsync(
        int cycleDay,
        List<RecurringPayment> activeRecurringPayments,
        CancellationToken cancellationToken = default) =>
        (await GetDashboardAlertsAsync(cycleDay, activeRecurringPayments, DateOnly.MinValue, cancellationToken)).Alerts;

    internal async Task<(List<object> Alerts, List<object> Skipped, decimal Essentials, decimal Growth, decimal Rewards)> GetDashboardAlertsAsync(
        int cycleDay,
        List<RecurringPayment> activeRecurring,
        DateOnly cycleStart,
        CancellationToken cancellationToken)
    {
        var occurrences = await _occurrenceLedger.GetPendingDueAsync(activeRecurring, cancellationToken);
        var recentlySkipped = await _occurrenceLedger.GetRecentlySkippedAsync(
            activeRecurring, _financialClock.Today.AddDays(-SkippedBillDays), cancellationToken);
        if (occurrences.Count == 0 && recentlySkipped.Count == 0) return ([], [], 0m, 0m, 0m);

        var partiallyPaid = occurrences.Where(o => o.Status == RecurringOccurrenceStatus.PartiallyPaid).ToList();
        var transactionsByOcc = new Dictionary<(string PaymentId, DateOnly Date), List<Transaction>>();
        if (partiallyPaid.Count > 0)
        {
            var occurrenceDates = partiallyPaid.Select(o => o.OccurrenceDate).Distinct().ToList();
            var paymentIds = partiallyPaid.Select(o => o.RecurringPaymentId).Distinct().ToList();
            var transactions = await _context.Transactions
                .AsNoTracking()
                .Where(t => t.RecurringPaymentId != null
                    && paymentIds.Contains(t.RecurringPaymentId)
                    && t.RecurringOccurrenceDate != null
                    && occurrenceDates.Contains(t.RecurringOccurrenceDate.Value))
                .ToListAsync(cancellationToken);

            transactionsByOcc = transactions
                .GroupBy(t => (PaymentId: t.RecurringPaymentId!, Date: t.RecurringOccurrenceDate!.Value))
                .ToDictionary(g => g.Key, g => g.ToList());
        }

        // A legacy occurrence can carry no scheduled amount of its own; the parent's is the honest
        // fallback, and quoting zero would have understated a real bill rather than admitted it.
        var parentAmounts = activeRecurring.ToDictionary(
            payment => payment.Id,
            payment => Math.Abs(payment.Amount),
            StringComparer.Ordinal);

        decimal ScheduledFor(RecurringPaymentOccurrence occurrence) =>
            Math.Abs(occurrence.ScheduledAmount ?? parentAmounts.GetValueOrDefault(occurrence.RecurringPaymentId));

        decimal essentials = 0m, growth = 0m, rewards = 0m;
        var alerts = occurrences.Select(occurrence =>
        {
            var txs = transactionsByOcc.GetValueOrDefault((occurrence.RecurringPaymentId, occurrence.OccurrenceDate)) ?? [];
            // The shared helper, not a local copy: the discarded-marker rule and the compare-by-
            // magnitude rule have to be the same ones settlement and the shortfall surfaces apply.
            var paidSoFar = RecurringOccurrenceAmounts.PaidSoFar(txs);
            var scheduled = ScheduledFor(occurrence);
            var remaining = RecurringOccurrenceAmounts.Remaining(scheduled, paidSoFar);

            // Current occurrences already contribute through the dashboard cycle snapshot.
            var owed = occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid ? remaining : scheduled;
            if (occurrence.OccurrenceDate < cycleStart && parentAmounts.ContainsKey(occurrence.RecurringPaymentId))
            {
                if (string.Equals(occurrence.LedgerCategory, "Essentials", StringComparison.OrdinalIgnoreCase)) essentials += owed;
                if (string.Equals(occurrence.LedgerCategory, "Growth", StringComparison.OrdinalIgnoreCase)) growth += owed;
                if (string.Equals(occurrence.LedgerCategory, "Rewards", StringComparison.OrdinalIgnoreCase)) rewards += owed;
            }

            var (year, monthIndex, cycleLabel) = CycleOf(occurrence, cycleDay);
            return (object)new
            {
                id = occurrence.Id,
                recurringPaymentId = occurrence.RecurringPaymentId,
                name = occurrence.Name,
                amount = ObfuscationHelper.Obfuscate(owed),
                scheduledAmount = ObfuscationHelper.Obfuscate(scheduled),
                paidAmount = ObfuscationHelper.Obfuscate(paidSoFar),
                remainingAmount = ObfuscationHelper.Obfuscate(remaining),
                status = occurrence.Status,
                // The occurrence's own snapshot: review hides part payment for auto-deduct bills,
                // which the settlement endpoint rejects.
                paymentMode = occurrence.PaymentMode,
                category = occurrence.Category ?? string.Empty,
                ledgerCategory = occurrence.LedgerCategory ?? string.Empty,
                // The occurrence's frozen account, so confirming settles where this bill was
                // scheduled rather than wherever the schedule points now. Null on legacy rows; the
                // client falls back to the parent exactly as the server does.
                accountId = occurrence.AccountId,
                billingDate = occurrence.OccurrenceDate.ToString("yyyy-MM-dd"),
                year,
                month = monthIndex,
                cycleLabel
            };
        }).ToList();

        // The same shape as an alert, so undoing a skip can put the bill straight back on the list.
        var skipped = recentlySkipped.Select(item =>
        {
            var occurrence = item.Occurrence;
            var scheduled = ObfuscationHelper.Obfuscate(ScheduledFor(occurrence));
            var (year, monthIndex, cycleLabel) = CycleOf(occurrence, cycleDay);
            return (object)new
            {
                id = occurrence.Id,
                recurringPaymentId = occurrence.RecurringPaymentId,
                name = occurrence.Name,
                amount = scheduled,
                scheduledAmount = scheduled,
                paidAmount = ObfuscationHelper.Obfuscate(0m),
                remainingAmount = scheduled,
                status = occurrence.Status,
                paymentMode = occurrence.PaymentMode,
                category = occurrence.Category ?? string.Empty,
                ledgerCategory = occurrence.LedgerCategory ?? string.Empty,
                accountId = occurrence.AccountId,
                billingDate = occurrence.OccurrenceDate.ToString("yyyy-MM-dd"),
                year,
                month = monthIndex,
                cycleLabel,
                transactionId = item.Marker.Id
            };
        }).ToList();
        return (alerts, skipped, essentials, growth, rewards);
    }

    private static (int Year, int MonthIndex, string Label) CycleOf(RecurringPaymentOccurrence occurrence, int cycleDay)
    {
        var (month, year) = CategoryAttributionService.GetCycleMonthAndYearForDate(
            occurrence.OccurrenceDate.ToDateTime(TimeOnly.MinValue), cycleDay);
        var monthIndex = Array.IndexOf(Months, month) + 1;
        return (year, monthIndex, CategoryAttributionService.GetCycleRange(year, monthIndex, cycleDay).label);
    }
}
