using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class FinancialService
{
    // Past this many cycles the all-time series switches from one point per cycle to one per year,
    // so it stays a couple of dozen points however long the history is.
    internal const int AllTimeMonthlyCycleLimit = 24;

    private sealed record BucketTrends(
        List<ReportTrendPoint> Year,
        List<ReportTrendPoint> Last3,
        List<ReportTrendPoint> Last6,
        List<ReportTrendPoint> AllTime);

    private sealed record TrendRow(int Year, int MonthIndex, decimal Essentials, decimal Growth, decimal Stability, decimal Rewards);

    /// <summary>
    /// The bucket balance series behind the Insights trend, read only from <c>CycleBalance</c>
    /// snapshots (one narrow row per cycle, never a transaction replay).
    /// </summary>
    /// <remarks>
    /// Every series starts at the cycle of the user's first transaction. The snapshot cache can hold
    /// zero rows for earlier cycles -- opening a cycle before any activity materializes one -- and
    /// whether those exist depends on which cycles the user happened to open, so drawing them made
    /// the start of the line wander. Before any activity there is no history to show, so it is left
    /// out rather than drawn as a run of zeros. No series reaches past today's cycle.
    /// </remarks>
    private async Task<BucketTrends> BuildBucketTrendsAsync(
        int activeYear,
        int activeMonthIndex,
        int cycleDay,
        CancellationToken cancellationToken)
    {
        var empty = new BucketTrends([], [], [], []);
        var firstDate = await _context.Transactions
            .AsNoTracking()
            .OrderBy(transaction => transaction.Date)
            .Select(transaction => (DateTime?)transaction.Date)
            .FirstOrDefaultAsync(cancellationToken);
        if (firstDate is null) return empty;

        var (firstYear, firstMonth) = CategoryAttributionService
            .GetCycleYearAndMonthIndexForDate(TransactionDate.ToDateOnly(firstDate.Value), cycleDay);
        var (currentYear, currentMonth) = CategoryAttributionService
            .GetCycleYearAndMonthIndexForDate(_financialClock.Today, cycleDay);
        var firstOrdinal = Ordinal(firstYear, firstMonth);
        // A cycle in the future, even in a later year, rolls back to today's cycle rather than
        // leaving every range blank.
        var endOrdinal = Math.Min(Ordinal(activeYear, activeMonthIndex), Ordinal(currentYear, currentMonth));

        var (endYear, endMonth) = FromOrdinal(endOrdinal);
        var yearEndMonth = activeYear < currentYear ? 12 : activeYear == currentYear ? currentMonth : 0;
        // The rows the series read must exist; the walk resumes from the newest snapshot.
        var (throughYear, throughMonth) = yearEndMonth > 0 && Ordinal(activeYear, yearEndMonth) > endOrdinal
            ? (activeYear, yearEndMonth)
            : (endYear, endMonth);
        if (Ordinal(throughYear, throughMonth) < firstOrdinal) return empty;
        await _cycleBalanceService.EnsureComputedThroughAsync(throughYear, throughMonth, cycleDay, cancellationToken);

        // Year bounds first so the (UserId, Year, MonthIndex) key narrows the scan; the ordinal
        // filter after them is exact.
        async Task<List<TrendRow>> ReadAsync(int fromOrdinal, int toOrdinal, bool yearEndsOnly = false)
        {
            fromOrdinal = Math.Max(fromOrdinal, firstOrdinal);
            if (toOrdinal < fromOrdinal) return [];
            var (fromYear, _) = FromOrdinal(fromOrdinal);
            var (toYear, _) = FromOrdinal(toOrdinal);
            var query = _context.CycleBalances
                .AsNoTracking()
                .Where(balance => balance.Year >= fromYear && balance.Year <= toYear)
                .Where(balance =>
                    (balance.Year * 12) + balance.MonthIndex >= fromOrdinal &&
                    (balance.Year * 12) + balance.MonthIndex <= toOrdinal);
            if (yearEndsOnly)
            {
                query = query.Where(balance =>
                    balance.MonthIndex == 12 || (balance.Year * 12) + balance.MonthIndex == toOrdinal);
            }
            return await query
                .OrderBy(balance => balance.Year)
                .ThenBy(balance => balance.MonthIndex)
                .Select(balance => new TrendRow(
                    balance.Year,
                    balance.MonthIndex,
                    balance.EssentialsBalance,
                    balance.GrowthBalance,
                    balance.StabilityBalance,
                    balance.RewardsBalance))
                .ToListAsync(cancellationToken);
        }

        var year = yearEndMonth > 0
            ? await ReadAsync(Ordinal(activeYear, 1), Ordinal(activeYear, yearEndMonth))
            : [];
        var last6 = await ReadAsync(endOrdinal - 5, endOrdinal);
        var last3 = last6.Where(row => Ordinal(row.Year, row.MonthIndex) > endOrdinal - 3).ToList();
        var allTime = await ReadAsync(
            firstOrdinal,
            endOrdinal,
            yearEndsOnly: endOrdinal - firstOrdinal + 1 > AllTimeMonthlyCycleLimit);

        return new BucketTrends(
            year.Select(ToTrendPoint).ToList(),
            last3.Select(ToTrendPoint).ToList(),
            last6.Select(ToTrendPoint).ToList(),
            allTime.Select(ToTrendPoint).ToList());
    }

    private static int Ordinal(int year, int monthIndex) => (year * 12) + monthIndex;

    private static (int Year, int MonthIndex) FromOrdinal(int ordinal) =>
        ((ordinal - 1) / 12, ((ordinal - 1) % 12) + 1);

    private static ReportTrendPoint ToTrendPoint(TrendRow row) => new(
        $"{row.Year:D4}-{row.MonthIndex:D2}",
        Months[row.MonthIndex - 1],
        row.Essentials,
        row.Growth,
        row.Stability,
        row.Rewards);
}
