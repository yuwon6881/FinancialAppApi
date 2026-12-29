using System.Globalization;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Services;

// Pure projections the forecast and recurring tools quote verbatim, so the model never does the
// arithmetic itself: a ledger bucket's time-to-target and the normalized recurring cost.
public partial class AiAssistantService
{
    internal sealed record LedgerBalanceForecastResult(
        string LedgerCategory,
        decimal Target,
        decimal CurrentBalance,
        decimal Remaining,
        decimal? SavingsPerCycle,
        int? EstimatedCycles,
        string? EstimatedDate,
        string Status,
        IReadOnlyList<decimal> CycleSavings,
        string Assumption);

    // Project the balance using the average net change in cycles that had ledger activity.
    internal static LedgerBalanceForecastResult ComputeLedgerBalanceForecast(
        string ledgerCategory,
        decimal target,
        decimal currentBalance,
        IReadOnlyList<AiTransactionRow> transactions,
        IReadOnlyList<CycleKey> cycles,
        int cycleDay,
        DateTime today)
    {
        var remaining = Math.Max(0m, target - currentBalance);
        var perCycle = cycles
            .Select(cycle => CycleNetLedger(transactions, cycle, cycleDay, ledgerCategory))
            .Where(v => v.HasActivity)
            .Select(v => v.Amount)
            .ToList();

        if (remaining <= 0m)
        {
            return new LedgerBalanceForecastResult(
                ledgerCategory, target, currentBalance, 0m, perCycle.Count > 0 ? perCycle.Sum() / perCycle.Count : null,
                0, null, "already-reached", perCycle,
                $"Your current {ledgerCategory} balance already meets this target.");
        }
        if (perCycle.Count == 0)
        {
            return new LedgerBalanceForecastResult(
                ledgerCategory, target, currentBalance, remaining, null, null, null,
                "insufficient-cycle-data", perCycle,
                $"No cycles with activity were available to estimate a {ledgerCategory} savings rate.");
        }

        var rate = perCycle.Sum() / perCycle.Count;
        if (rate <= 0m)
        {
            return new LedgerBalanceForecastResult(
                ledgerCategory, target, currentBalance, remaining, rate, null, null,
                "not-currently-reachable", perCycle,
                $"Average {ledgerCategory} saved across {perCycle.Count} active cycle(s) is {rate} (<= 0); not currently on track.");
        }

        if (EstimateThirtyDayProjection(today, remaining, rate) is not { } estimate)
        {
            return new LedgerBalanceForecastResult(
                ledgerCategory, target, currentBalance, remaining, rate, null, null,
                "date-out-of-range", perCycle,
                $"The average net change in {ledgerCategory} projects a date beyond the supported calendar range.");
        }
        var (days, estimatedCycles) = estimate;
        var targetDate = today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new LedgerBalanceForecastResult(
            ledgerCategory, target, currentBalance, remaining, rate, estimatedCycles, targetDate,
            "estimated-from-completed-cycles", perCycle,
            $"Average net change in {ledgerCategory} across {perCycle.Count} active cycle(s); remaining = target minus current balance; projected as today + {days} days.");
    }

    private static (int Days, int Cycles)? EstimateThirtyDayProjection(DateTime today, decimal remaining, decimal rate)
    {
        var latest = DateOnly.MaxValue.DayNumber - DateOnly.FromDateTime(today).DayNumber;
        var scaledRemaining = remaining * 30m;
        if (scaledRemaining > rate * latest) return null;
        return ((int)Math.Ceiling(scaledRemaining / rate), (int)Math.Ceiling(remaining / rate));
    }

    private static (decimal Amount, bool HasActivity) CycleNetLedger(
        IReadOnlyList<AiTransactionRow> transactions, CycleKey cycle, int cycleDay, string ledgerCategory)
    {
        var range = CategoryAttributionService.GetCycleRange(cycle.Year, cycle.MonthIndex, cycleDay);
        var start = TransactionDate.StartOfDate(DateOnly.FromDateTime(range.start));
        var end = TransactionDate.ExclusiveEndOfDate(DateOnly.FromDateTime(range.end));
        var inCycle = transactions.Where(t => t.Timestamp >= start && t.Timestamp < end).ToList();
        if (inCycle.Count == 0) return (0m, false);
        var net = inCycle
            .Sum(t => CategoryAttributionService.GetCategoryAmount(new Models.Transaction
            {
                Amount = t.Amount,
                LedgerCategory = t.LedgerCategory
            }, ledgerCategory));
        return (net, true);
    }

    private static decimal MonthlyEquivalent(decimal amount, string frequency) => frequency.ToLowerInvariant() switch
    {
        "weekly" => amount * 52m / 12m,
        "annually" => amount / 12m,
        _ => amount // Monthly (and any unknown cadence) counts once per month
    };

    private static readonly RecurringOccurrenceService BillingDates =
        new(NullLogger<RecurringOccurrenceService>.Instance);

    // What one bill takes over the next 12 months, by the rule behind the app's Bill averages
    // (`buildRecurringYearProjection`): real due dates rather than a monthly rate times twelve, and
    // for a bill that ends within the year only the payments still to make.
    private static decimal YearAhead(AiRecurringRow row, DateOnly today)
    {
        var amount = Math.Abs(row.Amount);
        if (string.Equals(row.Frequency, "Weekly", StringComparison.OrdinalIgnoreCase))
            return MonthlyEquivalent(amount, row.Frequency) * 12m;

        var schedule = new RecurringPayment
        {
            StartDate = row.StartDate, EndDate = row.EndDate, DueDate = row.DueDate, Frequency = row.Frequency
        };
        // The day before the anniversary is the last one in the window, 29 February included.
        var windowEnd = new DateOnly(today.Year + 1, today.Month, 1).AddDays(today.Day - 1);
        var due = BillingDates.GetNextOccurrenceOnOrAfter(schedule, today);
        if (DateOnly.TryParseExact(row.EndDate, "yyyy-MM-dd", out var billEnd) && billEnd < windowEnd)
        {
            due = due is { } first && DateOnly.TryParseExact(row.NextDueDate, "yyyy-MM-dd", out var nextUnpaid)
                ? nextUnpaid > first ? nextUnpaid : first
                : null;
        }

        var limit = string.Equals(row.Frequency, "Annually", StringComparison.OrdinalIgnoreCase) ? 1 : 12;
        var count = 0;
        while (due is { } date && date < windowEnd && count < limit)
        {
            count++;
            due = BillingDates.GetNextOccurrenceOnOrAfter(schedule, date.AddDays(1));
        }
        return amount * count;
    }

    // Active recurring charges normalized to a common monthly basis and summed, plus what they take
    // over the next year and a per-ledger monthly breakdown, so cadence differences (weekly vs
    // annually) and end dates are reconciled by the server instead of left to the model to get right.
    internal static object BuildRecurringCostSummary(IReadOnlyList<AiRecurringRow> recurring, DateOnly today)
    {
        // A bill past its end date can still be switched on, but it no longer bills.
        var active = recurring
            .Where(r => r.Active
                && !(DateOnly.TryParseExact(r.EndDate, "yyyy-MM-dd", out var end) && end < today))
            .ToList();
        var annualTotal = active.Sum(r => YearAhead(r, today));
        var monthlyTotal = active.Sum(r => MonthlyEquivalent(Math.Abs(r.Amount), r.Frequency));
        var perLedger = active
            .GroupBy(r => r.LedgerCategory)
            .Select(g => new
            {
                ledgerCategory = g.Key,
                monthly = Math.Round(g.Sum(r => MonthlyEquivalent(Math.Abs(r.Amount), r.Frequency)), 2)
            })
            .OrderByDescending(x => x.monthly)
            .ToList();
        return new
        {
            note = "monthlyTotal is the current monthly rate of active charges (weekly x52/12, annually /12). " +
                "annualTotal is what is due over the next 12 months, so a bill that ends sooner counts only its remaining " +
                "payments, and monthlyAverage is that divided by 12: the app's Yearly total and Monthly average.",
            activeCount = active.Count,
            monthlyTotal = Math.Round(monthlyTotal, 2),
            annualTotal = Math.Round(annualTotal, 2),
            monthlyAverage = Math.Round(annualTotal / 12m, 2),
            perLedgerMonthly = perLedger
        };
    }
}
