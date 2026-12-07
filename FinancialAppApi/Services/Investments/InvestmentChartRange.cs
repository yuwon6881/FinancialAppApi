namespace FinancialAppApi.Services.Investments;

/// <summary>
/// The one place a chart range is interpreted. Both the portfolio chart and the
/// per-fund history read from here so a range accepted by the controller can
/// never mean something different to one of them.
/// </summary>
public static class InvestmentChartRange
{
    /// <summary>Charted output is capped at this many points regardless of range.</summary>
    public const int MaxPoints = 180;

    public static readonly string[] Allowed = ["1m", "3m", "6m", "1y", "3y", "5y", "all"];

    public static bool IsAllowed(string range)
        => Allowed.Contains(range, StringComparer.OrdinalIgnoreCase);

    /// <summary>The first date in range, or null for "all" (caller supplies its own earliest date).</summary>
    public static DateOnly? StartFor(string range, DateOnly today) => range.ToLowerInvariant() switch
    {
        "1m" => today.AddMonths(-1),
        "3m" => today.AddMonths(-3),
        "6m" => today.AddMonths(-6),
        "1y" => today.AddYears(-1),
        "3y" => today.AddYears(-3),
        "5y" => today.AddYears(-5),
        _ => null,
    };

    /// <summary>
    /// Ranges reaching back further than this draw settled months from the month-end snapshot
    /// cache and value only the days since: replaying every day of decades of activity is what
    /// made long ranges cost more each year.
    /// </summary>
    public const int MonthlyHistoryAfterDays = 400;

    public static bool UsesMonthlyHistory(DateOnly from, DateOnly today)
        => today.DayNumber - from.DayNumber > MonthlyHistoryAfterDays;

    /// <summary>
    /// Thins an ordered series to <see cref="MaxPoints"/>, always keeping the last
    /// entry: the newest point is the one the reader actually looks at.
    /// </summary>
    public static List<T> Sample<T>(List<T> values)
    {
        if (values.Count <= MaxPoints) return values;
        var interval = (int)Math.Ceiling(values.Count / (decimal)MaxPoints);
        var sampled = values.Where((_, index) => index % interval == 0).ToList();
        if (!ReferenceEquals(sampled[^1], values[^1]) && !Equals(sampled[^1], values[^1]))
            sampled.Add(values[^1]);
        return sampled;
    }

    /// <summary>
    /// Thins a date-ordered series to at most <see cref="MaxPoints"/> by time rather than by position,
    /// keeping the newest entry of each equal slice of the span plus the very first and last.
    /// </summary>
    /// <remarks>
    /// Price history older than the retention window survives only as month-end bars, so a decade
    /// of one fund is a few dozen monthly bars followed by years of daily ones. Taking every Nth
    /// item by position kept nearly all of the daily stretch and dropped most month-ends, drawing
    /// the older years as long straight lines. Slicing by days keeps every sparse month-end and
    /// thins only where bars are dense.
    /// </remarks>
    public static List<T> SampleByDate<T>(List<T> values, Func<T, DateOnly> dateOf)
    {
        if (values.Count <= MaxPoints) return values;
        var first = dateOf(values[0]).DayNumber;
        var span = dateOf(values[^1]).DayNumber - first;
        if (span <= 0) return [values[0], values[^1]];
        var sampled = new List<T>(MaxPoints + 2) { values[0] };
        var lastBucket = 0L;
        for (var index = 1; index < values.Count; index++)
        {
            // Bucket 0 is the first entry's own; each later entry replaces the previous one in its
            // bucket so the bucket keeps its newest value.
            var bucket = 1 + ((long)(dateOf(values[index]).DayNumber - first) * (MaxPoints - 2) / span);
            if (bucket == lastBucket && sampled.Count > 1) sampled[^1] = values[index];
            else sampled.Add(values[index]);
            lastBucket = bucket;
        }
        return sampled;
    }
}
