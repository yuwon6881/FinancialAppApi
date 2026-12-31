using FinancialAppApi.Models;
using FinancialAppApi.Services.Loans;

namespace FinancialAppApi.Services.Forecast;

/// <summary>
/// What a loan's own schedule says about the bill that repays it. The bill's amount stays the
/// instalment the user pays, but only the loan knows when it ends: its last instalment is usually
/// smaller, nothing is owed once it is repaid, and an interest-only loan still owes its whole
/// balance at the end of the term. Applies to dates the bill has not started tracking.
/// </summary>
internal sealed class LoanBillSchedule
{
    private readonly IReadOnlyList<LoanScheduleEntry> _schedule;
    private readonly bool _repaid;
    private readonly bool _interestOnly;

    private LoanBillSchedule(IReadOnlyList<LoanScheduleEntry> schedule, bool repaid, bool interestOnly)
    {
        _schedule = schedule;
        _repaid = repaid;
        _interestOnly = interestOnly;
    }

    /// <summary>Null when the loan's schedule is unknown: the bill's own amount and dates then stand.</summary>
    public static LoanBillSchedule? From(LoanView view)
    {
        // PayoffDate also names a payoff still ahead in the schedule, so repaid is judged from the
        // balance left by recorded payments. A replay without a usable cadence records no payments
        // and returns no schedule; that is unknown, not repaid.
        var repaid = view.SettlementActionId is not null
            || (view.Replay.OutstandingBalance <= 0m && view.Replay.Payments.Count > 0);
        if (!repaid && (view.Loan.ScheduleStatus == LoanScheduleStatus.Incomplete || view.Replay.FutureSchedule.Count == 0))
            return null;
        return new LoanBillSchedule(
            repaid ? [] : view.Replay.FutureSchedule,
            repaid,
            view.Loan.InterestMethod == LoanInterestMethod.InterestOnly);
    }

    /// <summary>What an untracked instalment on <paramref name="date"/> owes, given the bill's amount.</summary>
    public decimal Owed(DateOnly date, decimal billAmount)
    {
        if (_repaid) return 0m;
        var last = _schedule[^1];
        // The bill's day can have moved since the loan was set up, so the last payment is found by month.
        if (LoanTermSchedule.SamePeriod(date, last.OccurrenceDate)) return _interestOnly ? billAmount : last.Payment;
        return date > last.OccurrenceDate ? 0m : billAmount;
    }

    /// <summary>The balance an interest-only loan still owes after its last instalment, and when.</summary>
    public (DateOnly Date, decimal Amount)? FinalBalance()
    {
        if (_repaid || !_interestOnly) return null;
        var last = _schedule[^1];
        return last.BalanceAfter > 0m ? (last.OccurrenceDate, last.BalanceAfter) : null;
    }
}
