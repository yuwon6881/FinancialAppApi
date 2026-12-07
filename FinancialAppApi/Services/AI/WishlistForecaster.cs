using System.Globalization;
using FinancialAppApi.Database;

namespace FinancialAppApi.Services;

// Phase 6: server-side wishlist forecasting. The math is deliberately deterministic and
// lives here (not in the model) so a "how long until I can afford X" answer is numerically
// verifiable AND identical to what the app's own Wishlist page shows the user -- an assistant
// that quotes a different timeline than the screen is a bug. It therefore mirrors
// the Rewards page and FinancialService.CalculatePastRewardsAverageFromTxs:
//   * the savings rate is the AVERAGE POSITIVE Rewards-ledger attribution across the last
//     cycles that had any activity (empty cycles are skipped, not averaged in as zero);
//   * when none of those cycles have positive Rewards, the current cycle's budget is the fallback;
//   * "remaining" is the item price minus the current free Rewards balance (AvailableFunds),
//     because wishlist goals are funded from unearmarked Rewards, not total net cash flow;
//   * income arrives at each cycle start (today's cycle is already paid), covers any deficit and
//     every unfinished commitment's share for that cycle first, and the date is the first cycle
//     start where the reward is covered (parity/reward-forecast.cases.json);
//   * a wishlist reference that matches more than one open item returns a clarification
//     marker instead of silently forecasting every item.
public partial class AiAssistantService
{
    internal enum WishlistForecastStatus
    {
        Estimated,
        AlreadyReached,
        NotReachable,
        InsufficientData,
        DateOutOfRange,
        MultipleMatches
    }

    // AvailableFunds is the current free Rewards balance (the pool's unassigned amount), matching
    // the Wishlist page. Detailed commitments supersede the flat rate for date estimates.
    // Today is the reference date for the
    // target date, and Cycles are the trailing cycles used to compute the gross savings rate.
    internal sealed record WishlistForecastPolicy(
        IReadOnlyList<AiWishlistRow> Wishlist,
        IReadOnlyList<AiTransactionRow> Transactions,
        IReadOnlyList<CycleKey> Cycles,
        int CycleDay,
        DateTime ActiveCycleStart,
        DateTime Today,
        string? WishlistReference,
        decimal AvailableFunds = 0m,
        decimal RequiredPerCycle = 0m,
        decimal? BudgetedRewardsPerCycle = null,
        IReadOnlyList<SavingsGoals.GoalPace>? Commitments = null,
        decimal CoverageDeficit = 0m);

    internal sealed record WishlistForecastResult(
        int WishlistItemId,
        string Name,
        decimal Price,
        decimal AvailableFunds,
        decimal RemainingAmount,
        decimal? TypicalSavingsPerCycle,
        int? EstimatedCycles,
        string? EstimatedDate,
        WishlistForecastStatus Status,
        IReadOnlyList<decimal> CycleSavings,
        string Assumption,
        IReadOnlyList<string>? Candidates = null);

    internal static IReadOnlyList<WishlistForecastResult> ComputeWishlistForecast(WishlistForecastPolicy policy)
    {
        // Resolve which item(s) the user meant. A concrete reference wins; ambiguity is
        // surfaced as a clarification rather than forecasting the whole list. Explicitly named
        // open rewards remain forecastable even when another reward currently has focus.
        var open = policy.Wishlist.Where(w => !w.IsPurchased).ToList();
        if (open.Count == 0) return [];
        List<AiWishlistRow> candidates;
        if (!string.IsNullOrWhiteSpace(policy.WishlistReference))
        {
            var reference = policy.WishlistReference.Trim();
            var matched = open
                .Where(w => w.Name.Contains(reference, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matched.Count > 1)
            {
                return
                [
                    new WishlistForecastResult(
                        matched[0].Id, reference, 0m, policy.AvailableFunds, 0m, null, null, null,
                        WishlistForecastStatus.MultipleMatches, [],
                        $"\"{reference}\" matches {matched.Count} open wishlist items; ask which one.",
                        matched.Select(w => w.Name).ToList())
                ];
            }
            candidates = matched.Count == 1
                ? matched
                : open.Where(w => w.IsActive).ToList();
            if (candidates.Count == 0)
                candidates = [open.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).First()];
        }
        else
        {
            candidates = open.Where(w => w.IsActive).ToList();
            if (candidates.Count == 0)
                candidates = [open.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).First()];
        }

        // Positive Rewards-ledger attribution per cycle, but ONLY over cycles that actually had
        // transactions -- exactly like FinancialService.CalculatePastRewardsAverageFromTxs, which
        // divides total past Rewards by the count of active months (not the full window). A cycle
        // with no activity is skipped, never averaged in as a zero.
        var perCycleRewards = policy.Cycles
            .Select(cycle => CyclePositiveRewards(policy.Transactions, cycle, policy.CycleDay))
            .Where(v => v.HasActivity)
            .Select(v => v.Rewards)
            .ToList();
        var historicalRewards = perCycleRewards.Sum();
        var hasRewardsHistory = historicalRewards > 0m;
        var grossRate = hasRewardsHistory
            ? historicalRewards / perCycleRewards.Count
            : policy.BudgetedRewardsPerCycle ?? (perCycleRewards.Count > 0 ? 0m : (decimal?)null);
        var rate = grossRate.HasValue ? Math.Max(0m, grossRate.Value - policy.RequiredPerCycle) : (decimal?)null;
        var rateAssumption = hasRewardsHistory
            ? $"Average positive Rewards saved across {perCycleRewards.Count} active cycle(s), less {policy.RequiredPerCycle:0.00} per cycle reserved for savings goals"
            : $"Budgeted Rewards per cycle, less {policy.RequiredPerCycle:0.00} per cycle reserved for savings goals";

        // Detailed commitments reserve their own per-cycle pace, so they are projected against gross
        // income; a caller without them falls back to the flat rate net of their total pace.
        var detailed = policy.Commitments is not null;
        var income = detailed ? grossRate : rate;
        if (policy.Commitments is { Count: > 0 })
            rateAssumption = "Projected Rewards income covers existing shortages and current commitments until funded. Future renewals and optional transfers are excluded";

        return candidates.Select(w =>
        {
            var remaining = Math.Max(0m, w.Price - policy.AvailableFunds);
            if (remaining <= 0m)
            {
                return new WishlistForecastResult(
                    w.Id, w.Name, w.Price, policy.AvailableFunds, 0m, rate, 0, null,
                    WishlistForecastStatus.AlreadyReached, perCycleRewards,
                    "Your current Rewards balance already covers this item.");
            }
            if (rate is null)
            {
                return new WishlistForecastResult(
                    w.Id, w.Name, w.Price, policy.AvailableFunds, remaining, null, null, null,
                    WishlistForecastStatus.InsufficientData, perCycleRewards,
                    "There is no Rewards history or current income budget to estimate a savings rate.");
            }
            if (ToCents(income!.Value) <= 0m)
            {
                return new WishlistForecastResult(
                    w.Id, w.Name, w.Price, policy.AvailableFunds, remaining, rate, null, null,
                    WishlistForecastStatus.NotReachable, perCycleRewards,
                    !hasRewardsHistory && policy.BudgetedRewardsPerCycle is null
                        ? "No recent cycle had positive Rewards and there is no current income budget."
                        : $"{rateAssumption} leaves no free Rewards to put toward this item; not currently on track.");
            }

            var projection = ProjectRewardDate(
                DateOnly.FromDateTime(policy.Today), policy.CycleDay, remaining + policy.CoverageDeficit,
                income.Value, policy.Commitments ?? []);
            if (projection is not { } estimate)
            {
                return new WishlistForecastResult(
                    w.Id, w.Name, w.Price, policy.AvailableFunds, remaining, rate, null, null,
                    WishlistForecastStatus.DateOutOfRange, perCycleRewards,
                    $"{rateAssumption} projects a date beyond the supported calendar range.");
            }

            var (date, estimatedCycles) = estimate;
            return new WishlistForecastResult(
                w.Id, w.Name, w.Price, policy.AvailableFunds, remaining, rate, estimatedCycles,
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                WishlistForecastStatus.Estimated, perCycleRewards,
                $"{rateAssumption}; remaining = price minus free Rewards now; income arrives at each cycle start, so the date is the start of cycle {estimatedCycles} from now, matching the Rewards page.");
        }).ToList();
    }

    // Past the supported calendar (year 9999) from any start date.
    private const int MaxForecastCycles = 12 * 10_000;

    private static decimal ToCents(decimal amount) => Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    // Mirrors estimateRewardDate in wishlist.ts; parity/reward-forecast.cases.json is the contract.
    // Income arrives at each cycle start and today's cycle is already paid, so the reward becomes
    // affordable on a cycle start. Each cycle's income first covers what unfinished commitments
    // still need that cycle (this cycle's unpaid share up front, later shares repriced from the
    // cents still owed); once every commitment is funded the date jumps to the covering cycle.
    internal static (DateOnly Date, int Cycles)? ProjectRewardDate(
        DateOnly today, int cycleDay, decimal needed, decimal income, IReadOnlyList<SavingsGoals.GoalPace> goals)
    {
        var inflow = ToCents(income);
        if (needed <= 0m || inflow <= 0m) return null;
        var left = new decimal[goals.Count];
        var owed = ToCents(needed);
        for (var i = 0; i < goals.Count; i++)
        {
            var total = Math.Max(0m, ToCents(goals[i].Remaining));
            var due = Math.Min(total, Math.Max(0m, ToCents(goals[i].OutstandingThisCycle)));
            left[i] = total - due;
            owed += due;
        }

        long cycles = 0;
        while (owed > 0m)
        {
            cycles++;
            if (cycles > MaxForecastCycles) return null;
            if (left.All(amount => amount <= 0m))
            {
                var more = Math.Ceiling(owed / inflow);
                if (cycles + more - 1 > MaxForecastCycles) return null;
                cycles += (long)more - 1;
                break;
            }
            for (var i = 0; i < goals.Count; i++)
            {
                if (left[i] <= 0m) continue;
                var due = Math.Min(left[i], Math.Ceiling(left[i] / Math.Max(1L, goals[i].CyclesRemaining - cycles)));
                owed += due;
                left[i] -= due;
            }
            owed -= inflow;
        }

        var (year, monthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(today, cycleDay);
        var monthOffset = monthIndex - 1 + cycles;
        var targetYear = year + monthOffset / 12;
        if (targetYear > 9999) return null;
        // The clamped cycle start GetCycleRange would give, without its end, which a December 9999
        // cycle cannot represent.
        var targetMonth = (int)(monthOffset % 12) + 1;
        var startDay = Math.Min(cycleDay, DateTime.DaysInMonth((int)targetYear, targetMonth));
        return (new DateOnly((int)targetYear, targetMonth, startDay), (int)cycles);
    }

    // Sum of positive Rewards-ledger attribution in a cycle, and whether the cycle had any
    // transactions at all (drives the "active months" divisor). GetCategoryAmount routes
    // IncomeSplit/Transfer rows into their Rewards share, so this counts every way Rewards is fed.
    internal static (decimal Rewards, bool HasActivity) CyclePositiveRewards(
        IReadOnlyList<AiTransactionRow> transactions, CycleKey cycle, int cycleDay)
    {
        var range = CategoryAttributionService.GetCycleRange(cycle.Year, cycle.MonthIndex, cycleDay);
        var start = TransactionDate.StartOfDate(DateOnly.FromDateTime(range.start));
        var end = TransactionDate.ExclusiveEndOfDate(DateOnly.FromDateTime(range.end));
        var inCycle = transactions.Where(t => t.Timestamp >= start && t.Timestamp < end).ToList();
        if (inCycle.Count == 0) return (0m, false);
        var positiveRewards = inCycle
            .Select(t => CategoryAttributionService.GetCategoryAmount(new Models.Transaction
            {
                Amount = t.Amount,
                LedgerCategory = t.LedgerCategory
            }, "Rewards"))
            .Where(amount => amount > 0)
            .Sum();
        return (positiveRewards, true);
    }
}
