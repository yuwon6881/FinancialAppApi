using FinancialAppApi.Database;

namespace FinancialAppApi.Services.Stability;

/// <summary>
/// One marked withdrawal as the IOU sees it. <c>RemainingAtStart</c> is what it still owed when the
/// cycle opened (its original amount when it was taken out during the cycle); <c>Remaining</c> is
/// what it owes now. Entries arrive in replay order, the oldest first.
/// </summary>
public sealed record StabilityIouEntry(
    string Id,
    string OriginCycleKey,
    decimal OriginalAmount,
    decimal RemainingAtStart,
    decimal Remaining,
    int? RepaymentCycles);

public sealed record StabilityIouEntryPlan(
    string Id,
    string OriginCycleKey,
    decimal OriginalAmount,
    decimal Remaining,
    int RepaymentCycles,
    decimal Share);

public sealed record StabilityIouCycle(string CycleKey, decimal Payment, decimal OwedAfter);

public sealed record StabilityIouPlan(
    decimal Owed,
    decimal PaymentThisCycle,
    decimal PutBackThisCycle,
    decimal DueThisCycle,
    bool IsDeferred,
    string Status,
    decimal PaymentNextCycle,
    int EstimatedCyclesLeft,
    string? EstimatedClearCycleKey,
    IReadOnlyList<StabilityIouEntryPlan> Entries,
    IReadOnlyList<StabilityIouCycle> Schedule);

public static class StabilityIouStatus
{
    public const string Clear = "clear";
    public const string Deferred = "deferred";
    public const string Covered = "covered";
    public const string Due = "due";
}

/// <summary>
/// The emergency-fund IOU: one amount owed and one fixed payment per cycle.
/// <para>
/// Each withdrawal adds a share (its amount over its term, rounded up to the cent) to the payment
/// from the cycle after it left. A missed payment is not carried: it only leaves more owed. The
/// estimate assumes exactly the payment goes back each cycle. Each withdrawal gets its own share of
/// it, so two open at once each finish on their own term, and a share drops off once its withdrawal
/// is paid off. Mirrored in <c>lib/stabilityIou.ts</c> and pinned by
/// <c>parity/stability-iou.cases.json</c>.
/// </para>
/// <para>
/// Reaching the target clears whatever is still owed, so the plan never asks for more than the room
/// left under it: the payment that fills the fund is the last one.
/// </para>
/// </summary>
public static class StabilityIouPlanner
{
    public static StabilityIouPlan Compute(
        string currentCycleKey,
        decimal putBackThisCycle,
        IReadOnlyList<StabilityIouEntry> entries,
        decimal? roomToTarget = null)
    {
        var plans = entries.Select(entry =>
        {
            var term = Term(entry.RepaymentCycles);
            return new StabilityIouEntryPlan(
                entry.Id,
                entry.OriginCycleKey,
                Cents(entry.OriginalAmount),
                Math.Max(0m, Cents(entry.Remaining)),
                term,
                Share(entry.OriginalAmount, term));
        }).ToList();

        var owed = plans.Sum(entry => entry.Remaining);
        var putBack = Math.Max(0m, Cents(putBackThisCycle));
        var rawPayment = entries.Zip(plans)
            .Where(pair => string.CompareOrdinal(pair.First.OriginCycleKey, currentCycleKey) < 0)
            .Sum(pair => Math.Min(Math.Max(0m, Cents(pair.First.RemainingAtStart)), pair.Second.Share));

        if (owed <= 0m)
        {
            return new StabilityIouPlan(0m, 0m, putBack, 0m, false, StabilityIouStatus.Clear, 0m, 0, null, plans, []);
        }

        // A fund at its target owes nothing, so room only ever limits the plan while there is some.
        var room = roomToTarget is { } left && Cents(left) > 0m ? Cents(left) : (decimal?)null;
        var payable = Math.Min(owed, room ?? owed);
        var payment = Math.Min(rawPayment, putBack + payable);
        var due = Math.Max(0m, payment - putBack);
        var isDeferred = rawPayment <= 0m;
        var status = isDeferred
            ? StabilityIouStatus.Deferred
            : due <= 0m ? StabilityIouStatus.Covered : StabilityIouStatus.Due;

        var remaining = plans.Select(entry => entry.Remaining).ToArray();
        var schedule = new List<StabilityIouCycle>();

        void Schedule(string key, decimal amount, decimal[] asked)
        {
            Pay(remaining, asked, amount);
            payable -= amount;
            // The payment that fills the fund clears whatever is left.
            if (payable <= 0m) Array.Clear(remaining);
            schedule.Add(new StabilityIouCycle(key, amount, remaining.Sum()));
        }

        if (due > 0m)
        {
            // What is left of each share once this cycle's put-backs have gone against it.
            Schedule(currentCycleKey, due, entries.Zip(plans, (entry, plan) =>
            {
                if (string.CompareOrdinal(entry.OriginCycleKey, currentCycleKey) >= 0) return 0m;
                var start = Math.Max(0m, Cents(entry.RemainingAtStart));
                return Math.Max(0m, Math.Min(start, plan.Share) - Math.Max(0m, start - plan.Remaining));
            }).ToArray());
        }

        var cycleKey = NextCycleKey(currentCycleKey);
        var maxCycles = FinancialConstants.MaxStabilityRepaymentCycles * Math.Max(1, plans.Count) + 2;
        while (remaining.Sum() > 0m && schedule.Count < maxCycles)
        {
            var asked = plans.Select((entry, index) => Math.Min(remaining[index], entry.Share)).ToArray();
            Schedule(cycleKey, Math.Min(asked.Sum(), payable), asked);
            cycleKey = NextCycleKey(cycleKey);
        }

        var next = schedule.FirstOrDefault(cycle => cycle.CycleKey != currentCycleKey)?.Payment ?? 0m;
        return new StabilityIouPlan(
            owed,
            payment,
            putBack,
            due,
            isDeferred,
            status,
            next,
            schedule.Count,
            schedule.Count > 0 ? schedule[^1].CycleKey : null,
            plans,
            schedule);
    }

    /// <summary>What still fits under the target, or null when the fund has no target.</summary>
    public static decimal? RoomToTarget(decimal target, decimal balance) =>
        target > 0m ? Math.Max(0m, target - balance) : null;

    public static int Term(int? repaymentCycles) => Math.Clamp(
        repaymentCycles ?? FinancialConstants.DefaultStabilityRepaymentCycles,
        1,
        FinancialConstants.MaxStabilityRepaymentCycles);

    /// <summary>The withdrawal over its term, rounded up to the cent.</summary>
    public static decimal Share(decimal originalAmount, int term) =>
        Math.Ceiling(Math.Max(0m, Cents(originalAmount)) * 100m / term) / 100m;

    public static string CycleKey(int year, int monthIndex) => $"{year:0000}-{monthIndex:00}";

    public static string NextCycleKey(string cycleKey)
    {
        var year = int.Parse(cycleKey[..4]);
        var month = int.Parse(cycleKey[5..]);
        return month == 12 ? CycleKey(year + 1, 1) : CycleKey(year, month + 1);
    }

    /// <summary>Each withdrawal gets what it asked for, and anything beyond that goes to the oldest.</summary>
    private static void Pay(decimal[] remaining, decimal[] asked, decimal amount)
    {
        var left = amount;
        for (var index = 0; index < remaining.Length; index++) Apply(index, asked[index]);
        for (var index = 0; index < remaining.Length; index++) Apply(index, remaining[index]);

        void Apply(int index, decimal most)
        {
            var applied = Math.Min(left, Math.Min(remaining[index], most));
            remaining[index] -= applied;
            left -= applied;
        }
    }

    private static decimal Cents(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
