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
/// answers for that month, and the new day starts with the next month that has none. A month whose bill
/// is still to come keeps being asked for too: on the new day, or on the old one when the new day has
/// already passed.
/// </summary>
public sealed partial class RecurringOccurrenceLedgerService
{
    /// <summary>What a bill's dates were when it was changed, for the part that needs its new details.</summary>
    /// <param name="From">The first day the changed schedule can ask for.</param>
    /// <param name="FrequencyBefore">The frequency before the change.</param>
    /// <param name="Months">Months a date that stays whatever the change is answers for.</param>
    /// <param name="KeptOnOldDay">Dates to come that an earlier change left on their old day.</param>
    private sealed record ScheduleChange(
        DateOnly From, string FrequencyBefore, HashSet<DateOnly> Months, List<RecurringPaymentOccurrence> KeptOnOldDay)
    {
        /// <summary>This month's date on the schedule being replaced, when it is still to come and unpaid.</summary>
        public DateOnly? OpenDate { get; init; }

        /// <summary>Whether the bill had a date before that one, so it isn't only about to begin.</summary>
        public bool HasEarlierDate { get; init; }
    }

    private readonly Dictionary<string, ScheduleChange> _changes = new(StringComparer.Ordinal);

    private static DateOnly MonthOf(DateOnly date) => new(date.Year, date.Month, 1);

    private void StartAfterAnsweredMonths(RecurringPayment payment, ScheduleChange change)
    {
        var months = change.KeptOnOldDay.Select(row => MonthOf(row.OccurrenceDate)).Concat(change.Months)
            .Where(month => month >= MonthOf(change.From)).ToList();
        payment.OccurrenceTrackingStartDate = months.Count == 0 ? change.From : Later(change.From, months.Max().AddMonths(1));
        _changes[payment.Id] = change;
    }

    private DateOnly? ThisMonthsOpenDate(
        RecurringPayment payment,
        DateOnly today,
        DateOnly from,
        List<RecurringPaymentOccurrence> rows,
        List<RecurringPaymentOccurrence> replaced)
    {
        var row = replaced.Where(row => MonthOf(row.OccurrenceDate) == MonthOf(today)).MinBy(row => row.OccurrenceDate);
        if (row != null) return row.OccurrenceDate;
        // The month may not have been read yet, and then its date has no row.
        return _dates.GetNextOccurrenceOnOrAfter(payment, Later(from, TrackingStart(payment))) is { } date
            && MonthOf(date) == MonthOf(today) && rows.All(known => known.OccurrenceDate != date) ? date : null;
    }

    private async Task<bool> HasEarlierDateAsync(RecurringPayment payment, DateOnly date, CancellationToken cancellationToken) =>
        _dates.GetNextOccurrenceOnOrAfter(payment, DateOnly.MinValue) < date
        || await _context.RecurringPaymentOccurrences.AnyAsync(
            row => row.RecurringPaymentId == payment.Id && row.OccurrenceDate < date, cancellationToken);

    /// <summary>
    /// Puts back the dates still owed before the start of tracking: a month left open before one already
    /// paid, and this month's bill when its new day has passed. Call it with the bill's new details in
    /// place, since the dates it adds carry them.
    /// </summary>
    public void AskForOpenMonths(RecurringPayment payment)
    {
        if (!_changes.Remove(payment.Id, out var change)) return;
        var kept = new List<RecurringPaymentOccurrence>();
        foreach (var row in change.KeptOnOldDay)
        {
            if (!change.Months.Contains(MonthOf(row.OccurrenceDate))
                && StaysOnOldDay(payment, row.OccurrenceDate, change, hasEarlierDate: true))
            {
                TakeDetails(row, payment);
                kept.Add(row);
                continue;
            }
            _context.RecurringPaymentOccurrences.Remove(row);
            _known.Remove((payment.Id, row.OccurrenceDate));
        }
        if (change.OpenDate is { } open
            && !change.Months.Contains(MonthOf(open))
            && StaysOnOldDay(payment, open, change, change.HasEarlierDate))
        {
            kept.Add(Materialize(payment, open, scheduleAuthorized: true));
        }
        StartAfterAnsweredMonths(payment, change with { KeptOnOldDay = kept });
        _changes.Remove(payment.Id);

        var answered = kept.Select(row => MonthOf(row.OccurrenceDate)).Concat(change.Months).ToHashSet();
        var cursor = change.From;
        while (_dates.GetNextOccurrenceOnOrAfter(payment, cursor) is { } date && date < TrackingStart(payment))
        {
            if (!answered.Contains(MonthOf(date))) Materialize(payment, date, scheduleAuthorized: true);
            cursor = date.AddDays(1);
        }
    }

    // Whether an unpaid date to come stays where it was, because the changed bill has no other day to
    // ask for it on. The new day has passed that month, or the bill now starts after it.
    private bool StaysOnOldDay(RecurringPayment payment, DateOnly date, ScheduleChange change, bool hasEarlierDate)
    {
        if (DateOnly.TryParseExact(payment.EndDate, "yyyy-MM-dd", out var end) && end < date) return false;
        DateOnly? DateIn(DateOnly month, DateOnly cursor) =>
            _dates.GetNextOccurrenceOnOrAfter(payment, cursor) is { } next && MonthOf(next) == month ? next : null;
        var month = MonthOf(date);
        if (DateIn(month, Later(change.From, month)) != null) return false;
        if (DateIn(month, month) != null) return true;
        if (IsMonthly(change.FrequencyBefore) != IsMonthly(payment.Frequency)) return false;
        if (IsMonthly(payment.Frequency)) return hasEarlierDate;
        // A yearly bill moved to a month that is still to come this year is asked for then.
        return _dates.GetNextOccurrenceOnOrAfter(payment, new DateOnly(date.Year, 1, 1)) is { } thisYear
            && thisYear.Year == date.Year && thisYear < change.From;
    }

    /// <summary>
    /// A deleted bill added again keeps the dates it had, so a month one of them answers for isn't asked
    /// for twice. Only a monthly bill is known to have had the same frequency when they were made.
    /// </summary>
    public async Task KeepAnsweredMonthsAsync(RecurringPayment payment, DateOnly from, CancellationToken cancellationToken)
    {
        if (!IsMonthly(payment.Frequency)) return;
        var rows = await _context.RecurringPaymentOccurrences
            .Where(row => row.RecurringPaymentId == payment.Id && row.OccurrenceDate >= MonthOf(from))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        foreach (var row in rows) Remember(row);
        StartAfterAnsweredMonths(payment, new ScheduleChange(
            from, payment.Frequency, rows.Select(row => MonthOf(row.OccurrenceDate)).ToHashSet(), []));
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
