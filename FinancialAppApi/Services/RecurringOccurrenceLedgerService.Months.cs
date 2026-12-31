using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>Which of a bill's recorded dates answer for their month when the bill is changed.</summary>
public enum MonthsAnswered
{
    /// <summary>Those of the schedule being replaced, and those an earlier change already counted.</summary>
    BySchedule,

    /// <summary>
    /// Every one: a bill made monthly isn't asked for in a month that has a date already, and a loan is
    /// paid on its own dates.
    /// </summary>
    ByAnyDate,

    /// <summary>
    /// None: a bill made yearly is a new arrangement, and a month paid until then doesn't answer for its
    /// first yearly date.
    /// </summary>
    ByNone
}

/// <summary>
/// A bill is asked for once in a calendar month. Moving its due day later in a month that already has
/// a date, whether paid, skipped, part paid or still open, doesn't add a second one: the date it has
/// answers for that month, and the new day starts with the next month that has none.
/// </summary>
public sealed partial class RecurringOccurrenceLedgerService
{
    private readonly Dictionary<string, (DateOnly From, HashSet<DateOnly> Months)> _answered = new(StringComparer.Ordinal);

    private static DateOnly MonthOf(DateOnly date) => new(date.Year, date.Month, 1);

    private void StartAfterAnsweredMonths(
        RecurringPayment payment, DateOnly from, IEnumerable<RecurringPaymentOccurrence> answers)
    {
        var months = answers.Select(row => MonthOf(row.OccurrenceDate)).Where(month => month >= MonthOf(from)).ToHashSet();
        payment.OccurrenceTrackingStartDate = months.Count == 0 ? from : Later(from, months.Max().AddMonths(1));
        _answered[payment.Id] = (from, months);
    }

    /// <summary>
    /// Puts back the dates still owed before the start of tracking. A month can be open while a later
    /// one is paid, for example when an early payment was deleted. Call it with the bill's new details
    /// in place, since the dates it adds carry them.
    /// </summary>
    public void AskForOpenMonths(RecurringPayment payment)
    {
        if (!_answered.Remove(payment.Id, out var answered)) return;
        var cursor = answered.From;
        while (_dates.GetNextOccurrenceOnOrAfter(payment, cursor) is { } date && date < TrackingStart(payment))
        {
            if (!answered.Months.Contains(MonthOf(date))) Materialize(payment, date, scheduleAuthorized: true);
            cursor = date.AddDays(1);
        }
    }

    /// <summary>
    /// A deleted bill added again keeps the dates it had, so a month one of them answers for isn't asked
    /// for twice. Only a monthly bill is known to have had the same frequency when they were made.
    /// </summary>
    public async Task KeepAnsweredMonthsAsync(RecurringPayment payment, CancellationToken cancellationToken)
    {
        if (!IsMonthly(payment.Frequency)) return;
        var from = TrackingStart(payment);
        var rows = await _context.RecurringPaymentOccurrences
            .Where(row => row.RecurringPaymentId == payment.Id && row.OccurrenceDate >= MonthOf(from))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        foreach (var row in rows) Remember(row);
        StartAfterAnsweredMonths(payment, from, rows);
        AskForOpenMonths(payment);
    }

    // Weekly is a frequency the app no longer offers, and reads as monthly.
    private static bool IsMonthly(string frequency) =>
        !string.Equals(frequency, "Annually", StringComparison.OrdinalIgnoreCase);

    public static MonthsAnswered AnsweredWhen(string frequencyBefore, string frequencyAfter) =>
        IsMonthly(frequencyBefore) == IsMonthly(frequencyAfter) ? MonthsAnswered.BySchedule
        : IsMonthly(frequencyAfter) ? MonthsAnswered.ByAnyDate : MonthsAnswered.ByNone;

    /// <summary>
    /// A loan's page pays the loan's own dates, which aren't its bill's once the bill's day has moved.
    /// Paying one, or undoing that, answers for or reopens the same month of the bill.
    /// </summary>
    public async Task FollowLoanDatesAsync(RecurringPayment payment, CancellationToken cancellationToken)
    {
        await PreserveThroughTodayAndResetFutureAsync(
            payment, preserveThroughToday: payment.Active, cancellationToken, answered: MonthsAnswered.ByAnyDate);
        if (payment.Active) AskForOpenMonths(payment);
    }
}
