using System.Text.Json.Nodes;
using FinancialAppApi.Database;
using FinancialAppApi.Services.Stability;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.AI.Tools;

// The user's plan: how income is split across buckets, and the stability (emergency) fund's
// position against its target. Reload obligations are counted as obligations still owed, never
// as movements (INVARIANTS: stability reload). The repayment schedule comes from the recovery
// planner itself: given only the total owed, the model assumed it was all due next cycle.
public sealed class GetBudgetPlanTool : IAiTool
{
    private const string ReloadRule =
        "Money taken out of Stability and marked to be put back is one IOU. Every withdrawal adds its amount over " +
        "its chosen term (rounded up to the cent) to one fixed payment per cycle, starting the cycle after it left. " +
        "All money into Stability counts as putting it back, including the ordinary salary share and a balance " +
        "correction upwards. It covers each withdrawal's share for the cycle first, then goes to the oldest " +
        "withdrawal. A missed payment is not carried forward; it only leaves more owed. A paid-off withdrawal drops " +
        "its share. Reaching the target clears everything owed. A withdrawal marked as not needing to be put back " +
        "creates nothing to repay.";

    private readonly AppDbContext _context;
    private readonly StabilityRecoveryService _stability;

    public GetBudgetPlanTool(AppDbContext context, StabilityRecoveryService stability)
    {
        _context = context;
        _stability = stability;
    }

    public string Name => "get_budget_plan";

    public string Description =>
        "The user's budget plan: the share of income allocated to Essentials, Growth, Stability, and Rewards, and the " +
        "Stability fund's (the emergency fund's) balance, target, and money taken out of it that still has to be put back -- with " +
        "the fixed payment this cycle, how much has gone back, and the cycle-by-cycle estimate. Pass extraWithdrawal for 'what if I take " +
        "another X out of my emergency fund': the result gives the new schedule. Use for Stability fund (emergency fund) questions and to " +
        "compare actual bucket spending (get_cycle_summary ledgerNet) with the plan. Quote its figures; never work out a " +
        "repayment yourself.";

    public JsonObject ParametersSchema { get; } = AiToolSchema.Object(
    [
        ("extraWithdrawal", AiToolSchema.Number("Hypothetical amount taken out of Stability today, for a what-if. Omit otherwise.", 0))
    ]);

    public AiToolSensitivity Sensitivity => AiToolSensitivity.MasksAmounts;

    public IReadOnlySet<string> AmountProperties { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "currentBalance", "targetStabilityFund", "percentReached", "stillNeeded", "owedBackFromDrawdowns",
        "clearedAtTargetThisCycle", "owed", "paymentThisCycle", "putBackThisCycle", "dueThisCycle", "paymentNextCycle",
        "original", "stillOwed", "perCycle", "putBack", "stillOwedAfter", "extraWithdrawal", "fundBalanceAfter",
        "changeFromCurrentPlan"
    };

    public string ProgressLabel(AiToolArgs args) => "Checking your budget plan";

    public async Task<AiToolResult> ExecuteAsync(AiToolArgs args, AiToolContext context, CancellationToken cancellationToken)
    {
        var extraWithdrawal = args.OptionalDecimal("extraWithdrawal", 0m, 1_000_000_000m);
        var setting = await _context.FinancialSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (setting == null)
            return AiToolResult.Of(new { configured = false, note = "The user has not set up a budget plan yet." });

        // The plan is withheld as a whole in sensitive mode, as the assistant always has.
        if (context.SensitiveMode)
            return AiToolResult.Of(new { configured = true, note = "The budget plan is hidden while sensitive mode is on." });

        var allocation = new
        {
            essentials = setting.EssentialsAlloc,
            growth = setting.GrowthAlloc,
            stability = setting.StabilityAlloc,
            rewards = setting.RewardsAlloc,
            note = "Fractions of income allocated to each bucket."
        };

        var schedule = await _stability.GetRecoveryScheduleAsync(setting, context.Today, cancellationToken);
        return AiToolResult.Of(new
        {
            configured = true,
            allocation,
            stabilityFund = new
            {
                currentBalance = schedule.CurrentBalance,
                targetStabilityFund = schedule.Target,
                percentReached = schedule.Target > 0 ? Math.Round(schedule.CurrentBalance / schedule.Target * 100m, 1) : (decimal?)null,
                stillNeeded = schedule.Target > 0 ? Math.Max(0m, schedule.Target - schedule.CurrentBalance) : (decimal?)null,
                owedBackFromDrawdowns = schedule.Outstanding,
                clearedAtTargetThisCycle = schedule.ClearedAtTargetThisCycle > 0m ? schedule.ClearedAtTargetThisCycle : (decimal?)null,
                note = schedule.Target > 0 ? null : "No stability fund target is set."
            },
            reloadPlan = schedule.Outstanding > 0m || extraWithdrawal > 0m ? DescribePlan(schedule, context.CycleDay) : null,
            whatIf = extraWithdrawal > 0m ? DescribeWhatIf(schedule, extraWithdrawal.Value, context) : null,
            overflowRedirect = string.IsNullOrWhiteSpace(setting.StabilityOverflowRedirect) ? null : setting.StabilityOverflowRedirect
        });
    }

    private static object DescribePlan(StabilityRecoverySchedule schedule, int cycleDay)
    {
        var plan = schedule.Plan;
        return new
        {
            rule = ReloadRule,
            owed = plan.Owed,
            currentCycle = new
            {
                cycle = Cycle(schedule.CycleKey, cycleDay),
                paymentThisCycle = plan.PaymentThisCycle,
                putBackThisCycle = plan.PutBackThisCycle,
                dueThisCycle = plan.DueThisCycle,
                status = plan.Status,
                firstPaymentNextCycle = plan.IsDeferred
            },
            paymentNextCycle = plan.PaymentNextCycle,
            estimatedCyclesLeft = plan.EstimatedCyclesLeft,
            estimatedClearCycle = plan.EstimatedClearCycleKey is { } clear ? Cycle(clear, cycleDay) : null,
            withdrawals = plan.Entries
                .Where(entry => entry.Remaining > 0m)
                .Select(entry => new
                {
                    tookOutInCycle = entry.OriginCycleKey,
                    original = entry.OriginalAmount,
                    stillOwed = entry.Remaining,
                    perCycle = entry.Share,
                    termCycles = entry.RepaymentCycles
                })
                .ToList(),
            upcoming = Upcoming(plan.Schedule, cycleDay, null),
            upcomingAssumes = "Exactly the payment goes back each cycle, each withdrawal getting its own share, and nothing else is taken out. A payment that fills the fund to its target is the last one, because reaching the target clears the rest. The salary share usually puts back more, so it often clears sooner."
        };
    }

    private static object DescribeWhatIf(StabilityRecoverySchedule schedule, decimal amount, AiToolContext context)
    {
        var balanceAfter = schedule.CurrentBalance - amount;
        // Replay clears the whole queue whenever the balance is at or above the target, so a
        // withdrawal that leaves the fund there owes nothing.
        var createsObligation = !(schedule.Target > 0m && balanceAfter >= schedule.Target);
        var entries = createsObligation
            ? schedule.Entries
                .Append(new StabilityIouEntry("what-if", schedule.CycleKey, amount, amount, amount, null))
                .ToList()
            : schedule.Entries.ToList();
        var withExtra = StabilityIouPlanner.Compute(
            schedule.CycleKey,
            schedule.Plan.PutBackThisCycle,
            entries,
            StabilityIouPlanner.RoomToTarget(schedule.Target, balanceAfter));
        return new
        {
            extraWithdrawal = amount,
            takenInCycle = schedule.CycleKey,
            fundBalanceAfter = balanceAfter,
            exceedsFundBalance = amount > schedule.CurrentBalance,
            createsObligation,
            reason = createsObligation
                ? "Nothing extra is due this cycle; from next cycle the payment rises by the amount over three cycles."
                : "The fund would still be at or above its target, so nothing has to be put back.",
            dueThisCycle = withExtra.DueThisCycle,
            paymentNextCycle = withExtra.PaymentNextCycle,
            estimatedCyclesLeft = withExtra.EstimatedCyclesLeft,
            upcoming = Upcoming(withExtra.Schedule, context.CycleDay, schedule.Plan.Schedule)
        };
    }

    private static List<object> Upcoming(
        IReadOnlyList<StabilityIouCycle> cycles,
        int cycleDay,
        IReadOnlyList<StabilityIouCycle>? baseline) =>
        cycles.Select(cycle => (object)new
        {
            cycle = Cycle(cycle.CycleKey, cycleDay),
            putBack = cycle.Payment,
            stillOwedAfter = cycle.OwedAfter,
            changeFromCurrentPlan = baseline == null
                ? (decimal?)null
                : cycle.Payment - (baseline.FirstOrDefault(item => item.CycleKey == cycle.CycleKey)?.Payment ?? 0m)
        }).ToList();

    private static object Cycle(string key, int cycleDay)
    {
        var cycle = new AiCycle(int.Parse(key[..4]), int.Parse(key[5..]));
        var range = AiCycleResolver.Range(cycle, cycleDay);
        return new { key, from = range.FirstDate.ToString("yyyy-MM-dd"), to = range.LastDate.ToString("yyyy-MM-dd") };
    }
}
