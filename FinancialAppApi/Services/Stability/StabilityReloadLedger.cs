using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Stability;

public readonly record struct ReloadMovement(
    DateOnly Date,
    decimal Change,
    decimal Repayment,
    bool Marked,
    string? TransactionId = null,
    DateTime? Timestamp = null,
    int? RepaymentCycles = null,
    // The part of a salary's repayment that was chosen on top of its ordinary share.
    decimal TopUp = 0m,
    // A balance correction. It counts by its net effect: see StabilityReloadLedger.
    bool Correction = false);

public sealed record ReloadObligation(
    string TransactionId,
    decimal OriginalAmount,
    decimal RemainingAmount,
    DateOnly? Date = null,
    int? RepaymentCycles = null);

public sealed record ReloadPlanPoint(DateTime EffectiveAt, decimal TargetStabilityFund);

public sealed record ReloadState(
    decimal Outstanding,
    DateOnly? OldestOutstandingDate,
    decimal MarkedThisRun,
    decimal RepaidThisRun,
    // Detailed entries are returned when the replay started with transaction identities. Entries
    // are retained after they are fully discharged so per-row status can still say "complete";
    // only the two totals below drop them.
    IReadOnlyList<ReloadObligation>? Obligations = null,
    // What is still owed, counted per obligation rather than per movement. OpenMarkedTotal sums the
    // original amount of every obligation with money still owing and OpenRepaidTotal sums what has
    // gone back against those same obligations, so a drawdown put back in full leaves both figures
    // entirely. By construction OpenMarkedTotal - OpenRepaidTotal == Outstanding: summing movements
    // instead let a settled drawdown keep inflating the reported total for as long as anything else
    // was owed.
    decimal OpenMarkedTotal = 0m,
    decimal OpenRepaidTotal = 0m,
    // What reaching the target dropped this run: the money still owed at each attainment, after any
    // put-back in the same movement. A withdrawal that leaves the fund at or above its target never
    // owed anything, so it is not counted. Lets the client say the IOU ended because the fund is
    // full, not because the money went back. Transient and never cached: a cycle replays
    // from its own opening snapshot, so this is always "dropped in this cycle".
    decimal ClearedAtTarget = 0m,
    // The fund reached its target at least once this run, which settled every withdrawal owed
    // before then -- including ones already put back in full, which ClearedAtTarget cannot show.
    bool ReachedTargetThisRun = false,
    // The net of the balance corrections made while money was owed, carried between cycles. Above
    // zero is what corrections put back, which a later one downwards takes away again; below zero is
    // what corrections took off the fund, which one upwards makes up for before it puts anything
    // back. Zero once nothing is owed.
    decimal Corrections = 0m);

/// <summary>Everything a cycle's replay starts from, so it can be run again with one more movement.</summary>
public sealed record ReloadPosition(
    ReloadState Opening,
    decimal OpeningBalance,
    IReadOnlyList<ReloadPlanPoint> PlanPoints,
    IReadOnlyList<ReloadMovement> Movements);

/// <summary>
/// Replays one cycle of the user's emergency-fund IOU. Every inflow (salary share and balance
/// correction included) puts money back. It first pays what each withdrawal asks for this cycle, so
/// two open at once each keep to their own plan, and anything beyond that goes to the oldest. Plan
/// points are processed chronologically, so a later target change cannot reopen an obligation
/// cleared under the target that was previously active.
/// <para>
/// A top-up chosen on a salary is the exception to posting order. It can be added by editing a
/// salary recorded before the withdrawal it is for, and the edit keeps the salary's posting time.
/// Whatever part of it found nothing owed at that point goes to the withdrawals recorded after it
/// in the same cycle; otherwise the money would reach the fund and leave the IOU as it was.
/// </para>
/// <para>
/// Balance corrections count by their net effect, because a second one often undoes the first, or
/// moves money between two accounts of the fund. Within a cycle, opposite corrections cancel as if
/// neither had been made. Across cycles, one downwards owes again what earlier ones put back, and
/// one upwards first makes up for earlier drops. A drop nobody took out is never owed by itself.
/// </para>
/// </summary>
public static class StabilityReloadLedger
{
    public static ReloadState Replay(
        ReloadState opening,
        decimal openingBalance,
        decimal target,
        IEnumerable<ReloadMovement> movements) =>
        Replay(
            opening,
            openingBalance,
            [new ReloadPlanPoint(DateTime.MinValue, target)],
            movements);

    public static ReloadState Replay(
        ReloadState opening,
        decimal openingBalance,
        IEnumerable<ReloadPlanPoint> planPoints,
        IEnumerable<ReloadMovement> movements)
    {
        // The obligation is this list and nothing else: what is owed is always its sum. A carried
        // obligation may have no date or source id, but its amount must still be discharged.
        // Entries stay once they are paid off so the Ledger can show per-withdrawal completion.
        var withdrawals = new List<OpenWithdrawal>();
        foreach (var obligation in opening.Obligations ?? [])
        {
            // A withdrawal settled in an earlier cycle has nothing left to repay or report.
            if (obligation.RemainingAmount <= 0m) continue;
            withdrawals.Add(new OpenWithdrawal(obligation)
            {
                Asked = Math.Min(
                    obligation.RemainingAmount,
                    StabilityIouPlanner.Share(
                        obligation.OriginalAmount, StabilityIouPlanner.Term(obligation.RepaymentCycles))),
            });
        }

        // The aggregate is authoritative for the amount. Detail that accounts for less of it (an
        // anonymous legacy carry handed on beside identified obligations) keeps the rest as the
        // oldest, anonymous entry instead of erasing it. It has no plan of its own to spread it
        // over, so it is asked for first.
        var unattributed = opening.Outstanding - withdrawals.Sum(entry => entry.Remaining);
        if (unattributed > 0m)
        {
            withdrawals.Insert(0, new OpenWithdrawal(null, opening.OldestOutstandingDate, unattributed, null)
            {
                Asked = unattributed,
            });
        }

        decimal Outstanding() => withdrawals.Sum(entry => entry.Remaining);

        var corrections = opening.Corrections;
        var running = openingBalance;
        var markedThisRun = 0m;
        var repaidThisRun = 0m;
        var clearedAtTarget = 0m;
        var reachedTarget = false;
        var unusedTopUp = 0m;
        var points = planPoints
            .OrderBy(point => Normalize(point.EffectiveAt))
            .ToList();

        var sortedMovements = CancelOppositeCorrections(movements
            .Select(m => (Movement: m, Timestamp: Normalize(m.Timestamp ?? m.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))))
            .OrderBy(x => x.Timestamp)
            .ToList());

        var pointIndex = 0;
        var activeTarget = points.Count > 0 ? points[0].TargetStabilityFund : 0m;

        bool IsAtTarget() => activeTarget > 0m && running >= activeTarget;

        void ClearAtTarget(decimal neverOwed = 0m)
        {
            reachedTarget = true;
            clearedAtTarget += Math.Max(0m, Outstanding() - neverOwed);
            foreach (var entry in withdrawals) entry.Remaining = 0m;
            // Attainment settles everything: nothing is owed, so nothing is reported as owed. Only
            // MarkedThisRun survives, as an audit total of what left the fund during this run.
            repaidThisRun = 0m;
        }

        void ApplyPlanPoint(ReloadPlanPoint point)
        {
            activeTarget = point.TargetStabilityFund;
            if (IsAtTarget()) ClearAtTarget();
        }

        void ApplyPlanPointsThrough(DateTime timestamp)
        {
            var normalized = Normalize(timestamp);
            while (pointIndex < points.Count)
            {
                var point = points[pointIndex];
                if (Normalize(point.EffectiveAt) > normalized) break;
                ApplyPlanPoint(point);
                pointIndex++;
            }
        }

        void RecordMarked(ReloadMovement movement)
        {
            var marked = -movement.Change;
            markedThisRun += marked;
            withdrawals.Add(new OpenWithdrawal(movement.TransactionId, movement.Date, marked, movement.RepaymentCycles));
        }

        decimal ApplyRepayment(decimal requested)
        {
            var repayment = Math.Min(Outstanding(), Math.Max(0m, requested));
            var left = repayment;
            foreach (var entry in withdrawals)
            {
                var paid = Math.Min(left, Math.Min(entry.Asked, entry.Remaining));
                entry.Asked -= paid;
                entry.Remaining -= paid;
                left -= paid;
            }
            foreach (var entry in withdrawals)
            {
                var paid = Math.Min(left, entry.Remaining);
                entry.Remaining -= paid;
                left -= paid;
            }

            repaidThisRun += repayment;
            return repayment;
        }

        // Newest first: paying it back again then follows the order the money first went back in.
        void OweAgain(decimal amount)
        {
            var left = amount;
            foreach (var entry in Enumerable.Reverse(withdrawals))
            {
                var owed = Math.Min(left, Math.Max(0m, entry.Original - entry.Remaining));
                entry.Remaining += owed;
                left -= owed;
            }
        }

        void ApplyCorrection(ReloadMovement movement)
        {
            if (movement.Change > 0m)
            {
                var madeUp = Math.Min(movement.Repayment, Math.Max(0m, -corrections));
                corrections += madeUp + ApplyRepayment(movement.Repayment - madeUp);
            }
            else
            {
                OweAgain(Math.Min(-movement.Change, Math.Max(0m, corrections)));
                corrections += movement.Change;
            }
        }

        if (sortedMovements.Count == 0)
        {
            while (pointIndex < points.Count)
            {
                ApplyPlanPoint(points[pointIndex]);
                pointIndex++;
            }
        }
        else
        {
            foreach (var (movement, timestamp) in sortedMovements)
            {
                ApplyPlanPointsThrough(timestamp);
                var wasAtTarget = IsAtTarget();
                running += movement.Change;

                if (movement.Marked && movement.Change < 0m) RecordMarked(movement);
                // The ordinary share goes first, so only a top-up larger than what it left owed has
                // anything over.
                unusedTopUp += Math.Clamp(movement.Repayment - Outstanding(), 0m, Math.Max(0m, movement.TopUp));
                if (movement.Correction) ApplyCorrection(movement);
                else ApplyRepayment(movement.Repayment);

                if (IsAtTarget())
                {
                    ClearAtTarget(wasAtTarget && movement.Marked ? Math.Max(0m, -movement.Change) : 0m);
                }
                else if (unusedTopUp > 0m && Outstanding() > 0m)
                {
                    unusedTopUp -= ApplyRepayment(unusedTopUp);
                }
                if (Outstanding() <= 0m) corrections = 0m;
            }

            while (pointIndex < points.Count)
            {
                ApplyPlanPoint(points[pointIndex]);
                pointIndex++;
            }
        }

        // Only obligations that still owe money are reported. An anonymous carried entry has no
        // original amount to compare against, so its remaining amount is all it can contribute --
        // that entry shrinks as it is discharged, which keeps the difference equal to Outstanding().
        var openMarkedTotal = 0m;
        var openRepaidTotal = 0m;
        foreach (var entry in withdrawals.Where(item => item.Remaining > 0m))
        {
            // Taking the larger of the two as the original keeps the difference equal to what is
            // still owed even for a malformed carried entry claiming more remaining than original.
            var original = entry.TransactionId is null ? entry.Remaining : Math.Max(entry.Original, entry.Remaining);
            openMarkedTotal += original;
            openRepaidTotal += original - entry.Remaining;
        }

        // In replay order: the cycle cache keeps the open entries verbatim, and sorting by date or
        // id would swap same-day withdrawals and complete the wrong Ledger row next cycle.
        return new ReloadState(
            Outstanding(),
            withdrawals.FirstOrDefault(entry => entry.Remaining > 0m)?.Date,
            markedThisRun,
            repaidThisRun,
            withdrawals.Where(entry => entry.TransactionId is not null).Select(entry => entry.ToObligation()).ToList(),
            openMarkedTotal,
            openRepaidTotal,
            clearedAtTarget,
            reachedTarget,
            Outstanding() > 0m ? corrections : 0m);
    }

    /// <summary>
    /// Takes away the part of each correction that an opposite one in the same cycle undoes, the
    /// latest first, so a mistyped balance leaves nothing behind once it is put right: not the money
    /// it seemed to put back, nor the target it seemed to reach.
    /// </summary>
    private static List<(ReloadMovement Movement, DateTime Timestamp)> CancelOppositeCorrections(
        List<(ReloadMovement Movement, DateTime Timestamp)> movements)
    {
        var open = new Stack<int>();
        for (var index = 0; index < movements.Count; index++)
        {
            if (!movements[index].Movement.Correction) continue;
            while (movements[index].Movement.Change != 0m && open.TryPeek(out var earlier)
                && Math.Sign(movements[earlier].Movement.Change) != Math.Sign(movements[index].Movement.Change))
            {
                var cancelled = Math.Min(
                    Math.Abs(movements[earlier].Movement.Change), Math.Abs(movements[index].Movement.Change));
                Shrink(earlier, cancelled);
                Shrink(index, cancelled);
                if (movements[earlier].Movement.Change == 0m) open.Pop();
            }
            if (movements[index].Movement.Change != 0m) open.Push(index);
        }
        return movements;

        void Shrink(int index, decimal by)
        {
            var (movement, timestamp) = movements[index];
            var change = movement.Change - (Math.Sign(movement.Change) * by);
            movements[index] = (movement with { Change = change, Repayment = Math.Max(0m, change) }, timestamp);
        }
    }

    /// <summary>What the next cycle opens with: the money still owed and the withdrawals that owe it.</summary>
    public static ReloadState CarryForward(ReloadState closing) =>
        new(
            closing.Outstanding,
            closing.OldestOutstandingDate,
            0m,
            0m,
            (closing.Obligations ?? []).Where(obligation => obligation.RemainingAmount > 0m).ToList(),
            Corrections: closing.Corrections);

    /// <summary>
    /// The most a salary's top-up may be: what the salary already put back, plus whatever more takes
    /// its own amount off what is owed.
    /// <para>
    /// It is replayed rather than taken as "owed less the ordinary share", because an edited salary
    /// keeps its posting time. Its share repays nothing recorded after it, so the top-up has more to
    /// cover, and a top-up that only stands in for a later put-back lowers nothing at all.
    /// </para>
    /// </summary>
    /// <param name="withoutSalary">The cycle as if this salary had never been recorded.</param>
    /// <param name="share">The salary's ordinary Stability share, with no top-up.</param>
    /// <param name="ceiling">What the salary and the target leave room for.</param>
    /// <param name="held">The top-up the salary was saved with, which a re-save must not take back.</param>
    public static decimal LargestTopUp(ReloadPosition withoutSalary, ReloadMovement share, decimal ceiling, decimal held)
    {
        var most = Math.Floor(Math.Max(0m, ceiling) * 100m) / 100m;
        var kept = Math.Clamp(held, 0m, most);
        var others = withoutSalary.Movements.ToList();

        decimal OwedWith(decimal topUp) => Replay(
            withoutSalary.Opening,
            withoutSalary.OpeningBalance,
            withoutSalary.PlanPoints,
            others
                .Append(share with
                {
                    Change = share.Change + topUp,
                    Repayment = share.Repayment + topUp,
                    TopUp = topUp,
                })
                .OrderBy(movement => movement.Date)
                .ThenBy(movement => movement.Timestamp)
                .ThenBy(movement => movement.TransactionId, StringComparer.Ordinal)).Outstanding;

        var owed = OwedWith(kept);
        var more = Math.Min(owed, most - kept);
        while (more > 0m)
        {
            var lowered = Math.Max(0m, owed - OwedWith(kept + more));
            if (lowered >= more) break;
            more = lowered;
        }
        return kept + more;
    }

    /// <summary>Describes one raw transaction when it is already a logical Stability movement.</summary>
    public static ReloadMovement? Describe(Transaction transaction)
    {
        var change = CategoryAttributionService.GetCategoryAmount(transaction, "Stability");
        return change == 0m ? null : DescribeCore(transaction, change);
    }

    public static bool CanCarryReloadStatus(Transaction transaction) =>
        !transaction.IsAccountBalanceAdjustment && Describe(transaction) is { Change: < 0m };

    /// <summary>
    /// Describes the generated Stability child together with its income parent. The parent is the
    /// logical salary movement; the child is only how the persisted balance is materialized.
    /// </summary>
    public static ReloadMovement? DescribeIncomeSplit(Transaction parent, decimal stabilityChange) =>
        stabilityChange == 0m ? null : DescribeCore(parent, stabilityChange);

    /// <summary>
    /// Describes a cycle's logical movements, omitting generated income children so a salary is not
    /// replayed twice.
    /// </summary>
    public static IReadOnlyList<ReloadMovement> DescribeAll(IEnumerable<Transaction> transactions)
    {
        var ordered = transactions
            .OrderBy(transaction => transaction.Date)
            .ThenBy(transaction => transaction.PostedAt)
            .ThenBy(transaction => transaction.Id, StringComparer.Ordinal)
            .ToList();
        var stabilityChildren = ordered
            .Where(transaction => transaction.Id.EndsWith("-split-Stability", StringComparison.Ordinal))
            .ToDictionary(transaction => transaction.Id[..^"-split-Stability".Length], StringComparer.Ordinal);
        var movements = new List<ReloadMovement>();

        foreach (var transaction in ordered)
        {
            if (transaction.Id.Contains("-split-", StringComparison.Ordinal)) continue;

            var movement = IsIncome(transaction)
                && stabilityChildren.TryGetValue(transaction.Id, out var stabilityChild)
                    ? DescribeIncomeSplit(
                        transaction,
                        CategoryAttributionService.GetCategoryAmount(stabilityChild, "Stability"))
                    : Describe(transaction);

            if (movement.HasValue) movements.Add(movement.Value);
        }

        return movements;
    }

    private static ReloadMovement DescribeCore(Transaction transaction, decimal change)
    {
        // Every inflow puts money back: the salary share, an accepted top-up, a transfer in and a
        // balance correction upwards all count. Whole cents, like the client replay, so the figure
        // round-trips through the numeric(18,2) cycle cache.
        // Except interest a commitment earns: it lands in the fund already set aside for that
        // commitment, so it is not free money to settle a withdrawal with. Counting it both raised the
        // commitment and paid down what the fund is owed.
        var commitmentInterest = SavingsGoals.SavingsGoalService.IsInterestTransaction(transaction);
        var repayment = change > 0m && !commitmentInterest ? Math.Round(change, 2, MidpointRounding.AwayFromZero) : 0m;
        var marked = !transaction.IsAccountBalanceAdjustment && change < 0m
            && !string.Equals(
                StabilityReloadIntent.Normalize(transaction.StabilityReloadIntent),
                StabilityReloadIntent.NotRequired,
                StringComparison.Ordinal);
        return new ReloadMovement(
            TransactionDate.ToDateOnly(transaction.Date),
            change,
            repayment,
            marked,
            transaction.Id,
            Normalize(transaction.PostedAt),
            transaction.StabilityRepaymentCycles,
            Math.Clamp(transaction.StabilityRecoveryTopUpAmount ?? 0m, 0m, repayment),
            transaction.IsAccountBalanceAdjustment && !commitmentInterest);
    }

    private static bool IsIncome(Transaction transaction) =>
        string.Equals(transaction.LedgerCategory, "Income", StringComparison.OrdinalIgnoreCase)
        || transaction.LedgerCategory.StartsWith("IncomeSplit:", StringComparison.OrdinalIgnoreCase);

    private static DateTime Normalize(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>A withdrawal while its cycle is replayed. An anonymous one only has what is left.</summary>
    private sealed class OpenWithdrawal(string? transactionId, DateOnly? date, decimal amount, int? repaymentCycles)
    {
        public OpenWithdrawal(ReloadObligation obligation)
            : this(obligation.TransactionId, obligation.Date, obligation.OriginalAmount, obligation.RepaymentCycles)
        {
            Remaining = obligation.RemainingAmount;
        }

        public string? TransactionId { get; } = transactionId;
        public DateOnly? Date { get; } = date;
        public decimal Original { get; } = amount;
        public decimal Remaining { get; set; } = amount;

        /// <summary>What its own plan still asks for this cycle: nothing in the cycle it was taken out.</summary>
        public decimal Asked { get; set; }

        public ReloadObligation ToObligation() =>
            new(TransactionId!, Original, Remaining, Date, repaymentCycles);
    }
}
