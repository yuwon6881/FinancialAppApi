using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.SavingsGoals;

public partial class SavingsGoalService
{
    /// <summary>
    /// Eligible bucket money on hand right now: the balance carried into the current cycle plus this cycle's
    /// bucket ledger movement. Mirrors how the dashboard and the AI context loader derive it, so
    /// the number the invariant is checked against is the number the user sees.
    /// </summary>
    public async Task<decimal> GetBucketBalanceAsync(
        string fundingBucket,
        int cycleDay,
        CancellationToken cancellationToken = default)
    {
        EnsureFundingBucket(fundingBucket);
        var today = _financialClock.Today;
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        var opening = await _cycleBalanceService.GetOpeningBalanceAsync(year, monthIndex, cycleDay);

        var (cycleStart, cycleEnd, _) = CategoryAttributionService.GetCycleRange(year, monthIndex, cycleDay);
        var startInclusive = TransactionDate.StartOfDate(DateOnly.FromDateTime(cycleStart));
        var endExclusive = TransactionDate.ExclusiveEndOfDate(DateOnly.FromDateTime(cycleEnd));

        var cycleTxs = await _context.Transactions
            .AsNoTracking()
            .Where(t => t.Date >= startInclusive && t.Date < endExclusive)
            .ToListAsync(cancellationToken);

        var openingBalance = fundingBucket switch
        {
            SavingsGoalFundingBucket.Essentials => opening.essentials,
            SavingsGoalFundingBucket.Growth => opening.growth,
            SavingsGoalFundingBucket.Stability => opening.stability,
            _ => opening.rewards,
        };
        return openingBalance + cycleTxs.Sum(t => CategoryAttributionService.GetCategoryAmount(t, fundingBucket));
    }

    internal async Task<decimal> GetCommittedTotalAsync(
        string fundingBucket,
        CancellationToken cancellationToken = default)
    {
        EnsureFundingBucket(fundingBucket);
        var cycleDay = await GetCycleDayAsync(cancellationToken);
        var pendingBucket = await GetPendingBucketRecurringAsync(fundingBucket, cycleDay, cancellationToken);
        var totalEarmarked = await _context.SavingsGoals
            .AsNoTracking()
            .Where(goal => goal.Status == SavingsGoalStatus.Active && goal.FundingBucket == fundingBucket)
            .SumAsync(goal => goal.EarmarkedAmount, cancellationToken);
        return MoneyRounding.RoundMoney(totalEarmarked + Math.Max(0m, pendingBucket));
    }

    private async Task<decimal> GetUnassignedAsync(
        string fundingBucket,
        int? cycleDay = null,
        CancellationToken cancellationToken = default)
    {
        EnsureFundingBucket(fundingBucket);
        var resolvedCycleDay = cycleDay ?? await GetCycleDayAsync(cancellationToken);
        var bucketBalance = await GetBucketBalanceAsync(fundingBucket, resolvedCycleDay, cancellationToken);
        var pendingBucket = await GetPendingBucketRecurringAsync(fundingBucket, resolvedCycleDay, cancellationToken);
        var totalEarmarked = await _context.SavingsGoals
            .Where(goal => goal.Status == SavingsGoalStatus.Active && goal.FundingBucket == fundingBucket)
            .SumAsync(goal => goal.EarmarkedAmount, cancellationToken);
        return SavingsGoalPacing.Unassigned(bucketBalance, totalEarmarked, pendingBucket);
    }

    /// <summary>
    /// Returns how much of a bucket's active commitments and pending bills is no longer backed by
    /// its ledger balance. Ordinary ledger entries remain recordable even when they describe real
    /// spending that crossed an earmark; completion must not spend that same earmark a second time.
    /// Callers hold the shared-pool mutation lease while reading this value.
    /// </summary>
    private async Task<decimal> GetCommitmentCoverageShortfallAsync(
        string fundingBucket,
        CancellationToken cancellationToken)
    {
        EnsureFundingBucket(fundingBucket);
        var cycleDay = await GetCycleDayAsync(cancellationToken);
        var bucketBalance = await GetBucketBalanceAsync(fundingBucket, cycleDay, cancellationToken);
        var pendingBucket = await GetPendingBucketRecurringAsync(fundingBucket, cycleDay, cancellationToken);
        var totalEarmarked = await _context.SavingsGoals
            .Where(goal => goal.Status == SavingsGoalStatus.Active && goal.FundingBucket == fundingBucket)
            .SumAsync(goal => goal.EarmarkedAmount, cancellationToken);

        return Math.Round(
            Math.Max(0m, totalEarmarked + pendingBucket - bucketBalance),
            2,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Holds an unsettled Rewards subscription out of the same pool that goals and wishlist claims
    /// use. Occurrence-tagged transactions are matched by their exact occurrence date; untagged
    /// transactions retain the legacy posting-date fallback because older ledger rows predate the
    /// occurrence column.
    /// </summary>
    private async Task<decimal> GetPendingBucketRecurringAsync(
        string fundingBucket,
        int cycleDay,
        CancellationToken cancellationToken)
    {
        EnsureFundingBucket(fundingBucket);
        var today = _financialClock.Today;
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        var range = CategoryAttributionService.GetCycleRange(year, monthIndex, cycleDay);
        var startOnly = DateOnly.FromDateTime(range.start);
        var endOnly = DateOnly.FromDateTime(range.end);
        var payments = await _context.RecurringPayments
            .AsNoTracking()
            .Where(payment => payment.Active)
            .ToListAsync(cancellationToken);

        var occurrences = await _recurringOccurrenceLedger.GetRangeAsync(
            payments, startOnly, endOnly, cancellationToken: cancellationToken);
        // A bill left unpaid in an earlier cycle is still owed from this bucket. Counting only the
        // current cycle's occurrences handed that money back as free, so a commitment or a reward
        // claim could take it and leave the arrears unpayable.
        var arrears = await _recurringOccurrenceLedger.GetPendingDueAsync(payments, cancellationToken);
        var activeIds = payments.Select(payment => payment.Id).ToHashSet(StringComparer.Ordinal);
        var claimed = occurrences
            .Concat(arrears.Where(occurrence => occurrence.OccurrenceDate < startOnly))
            .Where(occurrence => activeIds.Contains(occurrence.RecurringPaymentId))
            .ToList();

        // Only a partially paid occurrence needs its ledger rows read; every other status either
        // claims its full scheduled amount or claims nothing.
        var partiallyPaid = claimed
            .Where(occurrence => occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid)
            .ToList();
        Dictionary<(string PaymentId, DateOnly Date), decimal>? paidByOccurrence = null;
        if (partiallyPaid.Count > 0)
        {
            var partialPaymentIds = partiallyPaid.Select(o => o.RecurringPaymentId).Distinct(StringComparer.Ordinal).ToList();
            var partialDates = partiallyPaid.Select(o => o.OccurrenceDate).Distinct().ToList();
            var partialTransactions = await _context.Transactions
                .AsNoTracking()
                .Where(t => t.RecurringPaymentId != null
                    && partialPaymentIds.Contains(t.RecurringPaymentId)
                    && t.RecurringOccurrenceDate != null
                    && partialDates.Contains(t.RecurringOccurrenceDate.Value))
                .ToListAsync(cancellationToken);
            paidByOccurrence = RecurringOccurrenceAmounts.PaidByOccurrence(partialTransactions);
        }

        return SavingsGoalPacing.PendingAmount(claimed, fundingBucket, paidByOccurrence);
    }

    private async Task<int> GetCycleDayAsync(CancellationToken cancellationToken)
    {
        var setting = await _context.FinancialSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        return setting?.CycleDay ?? FinancialConstants.DefaultCycleDay;
    }

    private async Task<string> GetCurrentCycleKeyAsync(CancellationToken cancellationToken)
    {
        return CurrentCycleKey(_financialClock.Today, await GetCycleDayAsync(cancellationToken));
    }

    private static string CurrentCycleKey(DateOnly today, int cycleDay)
    {
        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        return $"{year:D4}-{monthIndex:D2}";
    }

    private static int NormalizeRecurrenceDay(int? recurrenceDay, int fallbackDay)
    {
        return Math.Clamp(recurrenceDay ?? fallbackDay, 1, 31);
    }

    /// <summary>
    /// The day a restored commitment repeats on. A deadline on the last day of a short month can
    /// stand for a later one (28 February for the 31st), so the remembered day is kept as long as it
    /// still lands on that deadline; anything else falls back to the deadline's own day.
    /// </summary>
    private static int RestoredRecurrenceDay(int? recurrenceDay, DateTime targetDate) =>
        recurrenceDay is >= 1 and <= 31
        && Math.Min(recurrenceDay.Value, DateTime.DaysInMonth(targetDate.Year, targetDate.Month)) == targetDate.Day
            ? recurrenceDay.Value
            : targetDate.Day;

    private static DateTime AddRecurringPeriod(DateTime currentDate, int recurrenceMonths, int recurrenceDay)
    {
        var nextMonth = currentDate.AddMonths(recurrenceMonths);
        var day = Math.Min(recurrenceDay, DateTime.DaysInMonth(nextMonth.Year, nextMonth.Month));
        return new DateTime(nextMonth.Year, nextMonth.Month, day);
    }

    private static SavingsGoalResult ExceedsAvailable(decimal headroom, string fundingBucket) =>
        new(
            SavingsGoalMutationStatus.ExceedsAvailable,
            Message: $"That would claim more {fundingBucket.ToLowerInvariant()} money than you have. Only {headroom:0.00} is unassigned.");

    private static SavingsGoalResult? Validate(SavingsGoal goal)
    {
        if (string.IsNullOrWhiteSpace(goal.Name))
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.NameRequired, Message: "Goal name is required.");
        }
        if (goal.Name.Length > FinancialConstants.MaxNameLength)
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.NameRequired, Message: $"Use a name of up to {FinancialConstants.MaxNameLength} characters.");
        }
        if (goal.TargetAmount <= 0m)
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.TargetInvalid, Message: "Goal target must be greater than zero.");
        }
        if (goal.TargetAmount > FinancialConstants.MaxMoneyAmount)
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.TargetInvalid, Message: $"Goal target cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.");
        }
        if (goal.TargetDate == default)
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.TargetDateInvalid, Message: "Goal target date is required.");
        }
        if (!IsAllowedFundingBucket(goal.FundingBucket))
        {
            return new SavingsGoalResult(
                SavingsGoalMutationStatus.FundingBucketInvalid,
                Message: SavingsGoalFundingBucket.CommitmentBucketMessage);
        }
        if (goal.IsRecurring && (goal.RecurrenceMonths < 1 || goal.RecurrenceMonths > 120))
        {
            return new SavingsGoalResult(SavingsGoalMutationStatus.RecurrenceInvalid, Message: "Repeat interval must be between 1 and 120 months.");
        }
        if (SavingsGoalPacing.PriorityRank(goal.Priority) == 1 && goal.Priority is not ("Medium" or null))
        {
            // Unknown priority strings would silently rank as Medium; normalise instead of guessing.
            goal.Priority = "Medium";
        }

        return null;
    }

    /// <summary>
    /// Whether a commitment may be funded from this bucket: Essentials or Rewards. Anything that
    /// creates, moves, restores, reopens or adds money to a commitment checks this.
    /// </summary>
    internal static bool IsAllowedFundingBucket([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? fundingBucket) =>
        fundingBucket is SavingsGoalFundingBucket.Essentials
            or SavingsGoalFundingBucket.Rewards;

    /// <summary>
    /// Whether this is one of the four ledger buckets. Reading a bucket's balance and what is set
    /// aside in it, or releasing money from an older commitment, works for all of them.
    /// </summary>
    internal static bool IsKnownFundingBucket([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? fundingBucket) =>
        fundingBucket is SavingsGoalFundingBucket.Essentials
            or SavingsGoalFundingBucket.Growth
            or SavingsGoalFundingBucket.Stability
            or SavingsGoalFundingBucket.Rewards;

    private static void EnsureFundingBucket(string fundingBucket)
    {
        if (!IsKnownFundingBucket(fundingBucket))
        {
            throw new ArgumentException("Choose a valid bucket: Essentials, Growth, Stability, or Rewards.", nameof(fundingBucket));
        }
    }
}
