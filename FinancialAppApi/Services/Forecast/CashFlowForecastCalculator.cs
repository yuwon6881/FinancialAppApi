using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Services.Forecast;

public static class ForecastBuckets
{
    public const string Essentials = "Essentials";
    public const string Growth = "Growth";
    public const string Stability = "Stability";
    public const string Rewards = "Rewards";

    public static readonly IReadOnlyList<string> All = [Essentials, Growth, Stability, Rewards];

    public static string? Normalize(string? bucket) =>
        All.FirstOrDefault(value => string.Equals(value, bucket, StringComparison.OrdinalIgnoreCase));
}

public static class ForecastItemKinds
{
    /// <summary>A scheduled recurring bill or loan instalment taken from the user's records.</summary>
    public const string Bill = "Bill";
    /// <summary>A temporary what-if line the user added to the scenario.</summary>
    public const string Scenario = "Scenario";
    /// <summary>An entry already in the ledger, dated after today.</summary>
    public const string Recorded = "Recorded";
}

/// <summary>
/// One dated movement inside the forecast. A positive amount adds money to its bucket and a
/// negative amount removes it. <see cref="Bucket"/> null means "income": it is divided across the
/// buckets by the same rules a real salary uses, including the Stability target cap.
/// <see cref="Group"/> is set on the bucket shares of one recorded income, which the ledger has
/// already divided, so they still read as a single movement.
/// </summary>
public sealed record ForecastItem(
    DateOnly Date,
    decimal Amount,
    string? Bucket,
    string Label,
    string Kind,
    string? SourceId = null,
    string? Group = null);

public sealed record ForecastAllocations(decimal Essentials, decimal Growth, decimal Stability, decimal Rewards);

public sealed record ForecastPeriod(DateOnly Start, DateOnly End, string Label, bool IsCurrent);

/// <summary>
/// One open commitment as its own page states it today: what it holds, what this cycle still asks
/// for, and what is left to spread over the cycles before its date.
/// </summary>
public sealed record ForecastCommitment(string Bucket, decimal Held, decimal DueThisCycle, decimal Remaining, int CyclesRemaining);

public sealed record CashFlowForecastInput(
    IReadOnlyList<ForecastPeriod> Periods,
    IReadOnlyDictionary<string, decimal> OpeningBalances,
    ForecastAllocations Allocations,
    decimal StabilityTarget,
    string? StabilityOverflowRedirect,
    // Income expected in every future cycle, landing on its first day. Null means unknown, never zero.
    decimal? IncomePerCycle,
    // Everyday Essentials spending per cycle beyond scheduled bills. Null means not included.
    decimal? EverydaySpendingPerCycle,
    IReadOnlyList<ForecastItem> Items)
{
    public IReadOnlyList<ForecastCommitment> Commitments { get; init; } = [];

    /// <summary>What is still owed back to the Stability fund today.</summary>
    public decimal StabilityOwed { get; init; }
}

public sealed record ForecastLine(
    DateOnly Date,
    string Label,
    string? Bucket,
    decimal Amount,
    string Kind,
    string? SourceId,
    // Shared by the per-bucket shares of one income split, so a reader can show the split as a
    // single movement; null on every other line. Name and date alone cannot tell a split from two moves.
    string? IncomeGroup = null);

public sealed record ForecastCycle(
    DateOnly Start,
    DateOnly End,
    string Label,
    bool IsCurrent,
    IReadOnlyDictionary<string, decimal> Opening,
    IReadOnlyDictionary<string, decimal> MoneyIn,
    IReadOnlyDictionary<string, decimal> MoneyOut,
    IReadOnlyDictionary<string, decimal> Closing,
    IReadOnlyList<ForecastLine> Lines,
    IReadOnlyList<string> ShortBuckets,
    bool StabilityTargetReached,
    // What commitments hold of each closing balance once every cycle so far has been set aside.
    // Never subtracted from Closing: setting money aside does not move it.
    IReadOnlyDictionary<string, decimal> Committed,
    decimal StabilityOwed);

public sealed record CashFlowForecastResult(
    IReadOnlyList<ForecastCycle> Cycles,
    bool IncomeKnown,
    bool EverydaySpendingIncluded,
    DateOnly? StabilityTargetReachedOn,
    // When everything owed back to Stability today is back, or settled by reaching the target.
    DateOnly? StabilityPutBackOn);

/// <summary>
/// Projects bucket balances forward cycle by cycle. Pure and clock-free: the caller supplies the
/// periods, the opening balances and every dated movement, so a scenario is just a different input.
/// <para>
/// Within a cycle, income lands on the cycle's first day (the cycle day is payday), then the
/// everyday spending allowance, then each dated item in date order. Income is split with
/// <see cref="IncomeSplitPlanner"/> against the Stability balance at that moment, so the cycle in
/// which the fund reaches its target automatically redirects the surplus the way the ledger would.
/// </para>
/// The current cycle receives no income: its salary is already in the opening balances.
/// </summary>
public static class CashFlowForecastCalculator
{
    public static CashFlowForecastResult Project(CashFlowForecastInput input)
    {
        var balances = ForecastBuckets.All.ToDictionary(
            bucket => bucket,
            bucket => MoneyRounding.RoundMoney(input.OpeningBalances.GetValueOrDefault(bucket)));
        var cycles = new List<ForecastCycle>(input.Periods.Count);
        DateOnly? reachedOn = null;
        var incomeSplits = 0;
        var targetSet = input.StabilityTarget > 0m;
        var reachedBeforeStart = targetSet && balances[ForecastBuckets.Stability] >= input.StabilityTarget;
        var owed = Math.Max(0m, MoneyRounding.RoundMoney(input.StabilityOwed));
        DateOnly? putBackOn = null;
        var commitments = CommitmentHoldings(input.Commitments, input.Periods.Count);

        foreach (var period in input.Periods)
        {
            var opening = Snapshot(balances);
            var moneyIn = Zero();
            var moneyOut = Zero();
            var lines = new List<ForecastLine>();
            var shortBuckets = new HashSet<string>(StringComparer.Ordinal);

            void RecordDailyShortfalls()
            {
                foreach (var bucket in ForecastBuckets.All)
                {
                    if (balances[bucket] < 0m && balances[bucket] < opening[bucket]) shortBuckets.Add(bucket);
                }
            }

            void Apply(DateOnly date, string label, string bucket, decimal amount, string kind, string? sourceId, string? incomeGroup = null)
            {
                amount = MoneyRounding.RoundMoney(amount);
                if (amount == 0m) return;
                balances[bucket] += amount;
                if (amount > 0m) moneyIn[bucket] += amount; else moneyOut[bucket] += -amount;
                lines.Add(new ForecastLine(date, label, bucket, amount, kind, sourceId, incomeGroup));
                // What is owed is read for the whole of today's cycle, so an entry already recorded
                // later in it has been counted.
                var alreadyCounted = period.IsCurrent && kind == ForecastItemKinds.Recorded;
                if (owed > 0m && amount > 0m && bucket == ForecastBuckets.Stability && !alreadyCounted)
                {
                    // The ledger's own rule: every inflow puts money back, and reaching the target
                    // settles the rest.
                    owed = targetSet && balances[bucket] >= input.StabilityTarget ? 0m : Math.Max(0m, owed - amount);
                    if (owed == 0m) putBackOn = date;
                }
                if (targetSet && !reachedBeforeStart && reachedOn is null
                    && balances[ForecastBuckets.Stability] >= input.StabilityTarget)
                {
                    reachedOn = date;
                }
            }

            void ApplyIncome(DateOnly date, string label, decimal amount, string kind, string? sourceId)
            {
                amount = MoneyRounding.RoundMoney(amount);
                var split = IncomeSplitPlanner.Resolve(
                    amount,
                    input.Allocations.Essentials,
                    input.Allocations.Growth,
                    input.Allocations.Stability,
                    input.Allocations.Rewards,
                    balances[ForecastBuckets.Stability],
                    input.StabilityTarget,
                    input.StabilityOverflowRedirect,
                    0m);
                var cents = IncomeSplitPlanner.AllocateCents(decimal.ToInt64(amount * 100m),
                    [split.Essentials, split.Growth, split.Stability, split.Rewards]);
                var group = $"income-{++incomeSplits}";
                for (var index = 0; index < cents.Length; index++)
                {
                    Apply(date, label, ForecastBuckets.All[index], cents[index] / 100m, kind, sourceId, group);
                }
            }

            if (!period.IsCurrent && input.IncomePerCycle is { } incomePerCycle)
            {
                // Pay already recorded for this cycle is part of what the cycle brings in, not more.
                var recorded = input.Items
                    .Where(item => item.Kind == ForecastItemKinds.Recorded && item.Group is not null
                        && item.Date >= period.Start && item.Date <= period.End)
                    .Sum(item => item.Amount);
                if (incomePerCycle > recorded)
                    ApplyIncome(period.Start, "Income", incomePerCycle - recorded, ForecastItemKinds.Scenario, null);
            }

            if (!period.IsCurrent && input.EverydaySpendingPerCycle is > 0m)
            {
                Apply(period.Start, "Everyday spending", ForecastBuckets.Essentials,
                    -input.EverydaySpendingPerCycle.Value, ForecastItemKinds.Scenario, null);
            }

            foreach (var day in input.Items
                         .Where(item => item.Date >= period.Start && item.Date <= period.End)
                         .OrderBy(item => item.Date)
                         .ThenBy(item => item.Kind, StringComparer.Ordinal)
                         .ThenBy(item => item.Label, StringComparer.Ordinal)
                         .GroupBy(item => item.Date))
            {
                // Later income can cover a deficit, but it cannot cover yesterday's bill on time.
                // Same-day movements net together because their intraday times are unknown.
                if (day.Key > period.Start) RecordDailyShortfalls();
                foreach (var item in day)
                {
                    var bucket = ForecastBuckets.Normalize(item.Bucket);
                    if (bucket is not null) Apply(item.Date, item.Label, bucket, item.Amount, item.Kind, item.SourceId, item.Group);
                    else if (item.Amount > 0m) ApplyIncome(item.Date, item.Label, item.Amount, item.Kind, item.SourceId);
                }
            }
            RecordDailyShortfalls();
            // A deficit carried in from an earlier cycle still ends this one below zero.
            shortBuckets.UnionWith(ForecastBuckets.All.Where(bucket => balances[bucket] < 0m));

            var closing = Snapshot(balances);
            cycles.Add(new ForecastCycle(
                period.Start,
                period.End,
                period.Label,
                period.IsCurrent,
                opening,
                moneyIn,
                moneyOut,
                closing,
                lines,
                ForecastBuckets.All.Where(shortBuckets.Contains).ToList(),
                targetSet && closing[ForecastBuckets.Stability] >= input.StabilityTarget,
                commitments[cycles.Count],
                owed));
        }

        return new CashFlowForecastResult(
            cycles,
            input.IncomePerCycle.HasValue,
            input.EverydaySpendingPerCycle.HasValue,
            reachedOn,
            putBackOn);
    }

    /// <summary>
    /// What commitments hold in each bucket at the end of every period when each cycle's share is
    /// set aside. Later shares are repriced from the cents still owed, the same rule the Rewards
    /// estimate uses (<c>AiAssistantService.ProjectRewardDate</c>), and stop once a commitment is
    /// funded; a repeating commitment's next round is not guessed at.
    /// </summary>
    private static List<Dictionary<string, decimal>> CommitmentHoldings(IReadOnlyList<ForecastCommitment> commitments, int periods)
    {
        var held = Zero();
        var left = new decimal[commitments.Count];
        for (var index = 0; index < commitments.Count; index++)
        {
            var commitment = commitments[index];
            var due = Math.Clamp(commitment.DueThisCycle, 0m, Math.Max(0m, commitment.Remaining));
            left[index] = Math.Max(0m, commitment.Remaining) - due;
            held[commitment.Bucket] += Math.Max(0m, commitment.Held) + due;
        }

        var byPeriod = new List<Dictionary<string, decimal>>(periods) { Snapshot(held) };
        for (var period = 1; period < periods; period++)
        {
            for (var index = 0; index < commitments.Count; index++)
            {
                if (left[index] <= 0m) continue;
                var cyclesLeft = Math.Max(1, commitments[index].CyclesRemaining - period);
                var due = Math.Min(left[index], Math.Ceiling(left[index] * 100m / cyclesLeft) / 100m);
                left[index] -= due;
                held[commitments[index].Bucket] += due;
            }
            byPeriod.Add(Snapshot(held));
        }
        return byPeriod;
    }

    private static Dictionary<string, decimal> Zero() => ForecastBuckets.All.ToDictionary(bucket => bucket, _ => 0m);

    private static Dictionary<string, decimal> Snapshot(Dictionary<string, decimal> balances) =>
        new(balances, StringComparer.Ordinal);
}
