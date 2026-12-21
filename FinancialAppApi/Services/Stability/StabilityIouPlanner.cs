using FinancialAppApi.Database;

namespace FinancialAppApi.Services.Stability;

/// <summary>
/// One marked withdrawal as the IOU sees it. <c>RemainingAtStart</c> is what it still owed when the
/// cycle opened (its original amount when it was taken out during the cycle); <c>Remaining</c> is
/// what it owes now. Entries arrive in replay (oldest-first) order.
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
/// estimate assumes exactly the payment goes back each cycle, oldest withdrawal first, with a share
/// dropping off once its withdrawal is paid off. Mirrored in <c>lib/stabilityIou.ts</c> and pinned
/// by <c>parity/stability-iou.cases.json</c>.
/// </para>
/// </summary>
public static class StabilityIouPlanner
{
    public static StabilityIouPlan Compute(
        string currentCycleKey,
        decimal putBackThisCycle,
        IReadOnlyList<StabilityIouEntry> entries)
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

        var payment = Math.Min(rawPayment, putBack + owed);
        var due = Math.Max(0m, payment - putBack);
        var isDeferred = rawPayment <= 0m;
        var status = isDeferred
            ? StabilityIouStatus.Deferred
            : due <= 0m ? StabilityIouStatus.Covered : StabilityIouStatus.Due;

        var remaining = plans.Select(entry => entry.Remaining).ToArray();
        var schedule = new List<StabilityIouCycle>();
        if (due > 0m)
        {
            Pay(remaining, due);
            schedule.Add(new StabilityIouCycle(currentCycleKey, due, remaining.Sum()));
        }

        var cycleKey = NextCycleKey(currentCycleKey);
        var maxCycles = FinancialConstants.MaxStabilityRepaymentCycles * Math.Max(1, plans.Count) + 2;
        while (remaining.Sum() > 0m && schedule.Count < maxCycles)
        {
            var cyclePayment = 0m;
            for (var index = 0; index < plans.Count; index++)
            {
                cyclePayment += Math.Min(remaining[index], plans[index].Share);
            }
            Pay(remaining, cyclePayment);
            schedule.Add(new StabilityIouCycle(cycleKey, cyclePayment, remaining.Sum()));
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

    private static void Pay(decimal[] remaining, decimal amount)
    {
        var left = amount;
        for (var index = 0; index < remaining.Length && left > 0m; index++)
        {
            var applied = Math.Min(remaining[index], left);
            remaining[index] -= applied;
            left -= applied;
        }
    }

    private static decimal Cents(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
