using FinancialAppApi.Models;
using FinancialAppApi.Services.Loans;

namespace FinancialAppApi.Services;

public sealed partial class RecurringOccurrenceLedgerService
{
    // Only inspect a loan when a pending final bill is already in this request.
    // A partial or resolved occurrence keeps its agreed target, including during Undo.
    private async Task AlignMaturityAsync(IReadOnlyCollection<RecurringPayment> payments, CancellationToken token)
    {
        var candidates = new Dictionary<string, RecurringPaymentOccurrence>();
        foreach (var payment in payments)
        {
            if (!payment.Active || !DateOnly.TryParseExact(payment.EndDate, "yyyy-MM-dd", out var end)) continue;
            // The inclusive end can fall between due dates. Check both candidate months,
            // including a 31st immediately before a short February.
            var start = new DateOnly(end.Year, end.Month, 1);
            var date = _dates.GetNextOccurrenceOnOrAfter(payment, start)
                ?? _dates.GetNextOccurrenceOnOrAfter(payment, payment.Frequency == "Annually"
                    ? start.AddYears(-1) : start.AddMonths(-1));
            if (date is { } due && _known.TryGetValue((payment.Id, due), out var row)
                && row.Status == RecurringOccurrenceStatus.Pending)
                candidates[payment.Id] = row;
        }
        if (candidates.Count == 0) return;

        var views = await new LoanService(_context, this).GetLoansForBillsAsync(candidates.Keys, token);
        foreach (var (id, view) in views)
        {
            var row = candidates[id];
            if (view.Loan.ScheduleStatus == LoanScheduleStatus.Incomplete ||
                view.Loan.InterestMethod == LoanInterestMethod.InterestOnly ||
                view.RecurringPayment == null || Math.Abs(view.RecurringPayment.Amount) != view.Replay.ScheduledPayment) continue;
            var regular = view.Replay.ScheduledPayment;
            var allowance = LoanAmortization.RoundingAllowance(view.Loan, view.Loan.ScheduleFrequency);
            if (row.ScheduledAmount is not { } current || Math.Abs(current - regular) > allowance) continue;
            // An earlier correction can move projected payoff away from this date. In that
            // case remove any previous rounding adjustment from the still-open final bill.
            var last = view.Replay.FutureSchedule.LastOrDefault();
            row.ScheduledAmount = last != null && LoanTermSchedule.SamePeriod(last.OccurrenceDate, row.OccurrenceDate) &&
                last.BalanceAfter == 0m && Math.Abs(last.Payment - regular) <= allowance
                ? last.Payment : regular;
        }
    }
}
