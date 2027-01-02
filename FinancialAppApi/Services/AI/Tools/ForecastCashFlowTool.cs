using System.Text.Json.Nodes;
using FinancialAppApi.Services.Forecast;

namespace FinancialAppApi.Services.AI.Tools;

// The Forecast workspace, read by Ask AI. The scenario goes to the same CashFlowForecastService the
// workspace calls, so an answer here matches what the user sees there; nothing is projected twice
// and nothing is stored.
public sealed class ForecastCashFlowTool(CashFlowForecastService forecast) : IAiTool
{
    private const int DefaultCycles = 4;
    // Cycle totals are always returned; individual lines are capped to keep the result readable.
    private const int MaxLines = 40;

    public string Name => "forecast_cash_flow";

    public string Description =>
        "Run the app's Forecast (the same projection as the Forecast screen): each bucket's balance (Essentials, Growth, " +
        "Stability, Rewards) from today through the rest of this cycle and the next N cycles (default 4, max 12), taking " +
        "every upcoming recurring bill and loan instalment from the user's records. Each cycle also states what commitments " +
        "will hold (heldForCommitments), what is left after them (freeAfterCommitments) and what is still owed back to " +
        "Stability. Optional what-ifs: incomePerCycle " +
        "(split like a salary on each payday, Stability target cap included; omitted means income is unknown, so later " +
        "balances show bills only), everydaySpendingPerCycle (extra Essentials spending), whatIfs (dated one-off " +
        "spending from a bucket as a negative amount, money added to a bucket as positive, or extra income with no " +
        "bucket), and skipBills (billKey values from a previous result). Use for \"will I run short\", \"what will my " +
        "balance be next month\", \"can I afford X on a date\" and \"what if I spend/earn X\". For how long a bucket takes " +
        "to reach a target amount, use forecast_ledger_balance. Quote its figures; never recompute them, and say which " +
        "assumptions were included.";

    public JsonObject ParametersSchema { get; } = AiToolSchema.Object(
    [
        ("cycles", AiToolSchema.Integer("Whole cycles after the current one.", CashFlowForecastService.MinCycles, CashFlowForecastService.MaxCycles)),
        ("incomePerCycle", AiToolSchema.Number("Income arriving each payday. Omit when the user gave none.", 0)),
        ("everydaySpendingPerCycle", AiToolSchema.Number("Everyday Essentials spending per cycle beyond bills.", 0)),
        ("whatIfs", AiToolSchema.ObjectArray("Temporary dated changes.",
        [
            ("date", AiToolSchema.Date("When it happens.")),
            ("amount", new JsonObject { ["type"] = "number", ["description"] = "Negative takes money out, positive adds it." }),
            ("bucket", AiToolSchema.Enum("Bucket affected; omit for extra income split like a salary.", [.. ForecastBuckets.All])),
            ("label", AiToolSchema.String("Short name, up to 80 characters."))
        ], ["date", "amount", "label"], CashFlowForecastService.MaxItems)),
        ("skipBills", AiToolSchema.StringArray("billKey values of upcoming bills to leave out.", 50))
    ]);

    public AiToolSensitivity Sensitivity => AiToolSensitivity.HiddenWhenSensitive;

    public string ProgressLabel(AiToolArgs args) => "Running your forecast";

    public async Task<AiToolResult> ExecuteAsync(AiToolArgs args, AiToolContext context, CancellationToken cancellationToken)
    {
        var scenario = new CashFlowScenario(
            args.OptionalInt("cycles", CashFlowForecastService.MinCycles, CashFlowForecastService.MaxCycles) ?? DefaultCycles,
            args.OptionalDecimal("incomePerCycle", 0m, CashFlowForecastService.MaxAmount),
            args.OptionalDecimal("everydaySpendingPerCycle", 0m, CashFlowForecastService.MaxAmount),
            args.OptionalObjectArray("whatIfs", CashFlowForecastService.MaxItems).Select(ParseItem).ToList(),
            args.OptionalStringArray("skipBills", 50, 200));
        // The workspace's own rules, so the model is told exactly what the screen would reject.
        var error = CashFlowForecastService.Validate(scenario);
        if (error is not null) throw new AiToolArgumentException(error);

        var response = await forecast.ForecastAsync(scenario, cancellationToken);
        var result = response.Forecast;
        var lineBudget = MaxLines;
        var truncated = false;

        var cycles = result.Cycles.Select(cycle =>
        {
            var lines = Collapse(cycle.Lines);
            var shown = lines.Take(Math.Max(lineBudget, 0)).ToList();
            lineBudget -= shown.Count;
            truncated |= shown.Count < lines.Count;
            context.Evidence.RecordAll(AiEvidenceLedger.Recurring, shown.Select(line => PaymentId(line.SourceId)));
            return new
            {
                label = cycle.Label,
                start = cycle.Start,
                end = cycle.End,
                isCurrent = cycle.IsCurrent,
                opening = cycle.Opening,
                moneyIn = cycle.MoneyIn,
                moneyOut = cycle.MoneyOut,
                closing = cycle.Closing,
                heldForCommitments = cycle.Committed,
                freeAfterCommitments = cycle.Closing.ToDictionary(
                    pair => pair.Key, pair => pair.Value - cycle.Committed[pair.Key]),
                shortBuckets = cycle.ShortBuckets,
                stabilityTargetReached = cycle.StabilityTargetReached,
                stillOwedToStability = cycle.StabilityOwed,
                lines = shown.Select(line => new
                {
                    date = line.Date,
                    label = line.Label,
                    bucket = line.Bucket ?? "Split across buckets",
                    amount = line.Amount,
                    kind = line.Kind switch
                    {
                        ForecastItemKinds.Bill => "Bill",
                        ForecastItemKinds.Recorded => "Already recorded",
                        _ => "What-if",
                    },
                    billKey = line.SourceId
                }).ToList(),
                linesNotShown = lines.Count > shown.Count ? lines.Count - shown.Count : (int?)null
            };
        }).ToList();

        return AiToolResult.Of(new
        {
            today = response.Today,
            stabilityTarget = response.StabilityTarget,
            stabilityTargetReachedOn = result.StabilityTargetReachedOn,
            stabilityPutBackOn = result.StabilityPutBackOn,
            incomeThisCycle = response.IncomeThisCycle,
            incomeKnown = result.IncomeKnown,
            everydaySpendingIncluded = result.EverydaySpendingIncluded,
            cycles,
            skippedBills = response.SkippedBills.Select(bill => new
            {
                date = bill.Date,
                label = bill.Label,
                bucket = bill.Bucket,
                amount = bill.Amount,
                billKey = bill.SourceId
            }).ToList(),
            assumptions = Assumptions(result, response.IncomeThisCycle)
        }, truncated: truncated);
    }

    private static CashFlowScenarioItem ParseItem(AiToolArgs item)
    {
        var date = item.OptionalDate("date") ?? throw new AiToolArgumentException("Each what-if needs a date.");
        var amount = item.OptionalDecimal("amount", -CashFlowForecastService.MaxAmount, CashFlowForecastService.MaxAmount)
            ?? throw new AiToolArgumentException("Each what-if needs an amount.");
        // Validate names the accepted buckets, so an unknown one passes through to be rejected there.
        var bucket = item.OptionalString("bucket", 64);
        return new CashFlowScenarioItem(date, amount, bucket, item.OptionalString("label", 200) ?? string.Empty);
    }

    // Income is split into one line per bucket; the model needs the movement, not its four shares.
    // Only a split's own shares combine: two halves of a move share a name and date but must stay
    // apart, or they would cancel into a zero line with no bucket.
    private static List<ForecastLine> Collapse(IReadOnlyList<ForecastLine> lines)
    {
        var result = new List<ForecastLine>(lines.Count);
        var splits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.IncomeGroup is null)
            {
                result.Add(line);
                continue;
            }
            if (!splits.TryGetValue(line.IncomeGroup, out var index))
            {
                splits[line.IncomeGroup] = result.Count;
                result.Add(line);
                continue;
            }
            var total = result[index];
            result[index] = total with
            {
                Bucket = total.Bucket == line.Bucket ? total.Bucket : null,
                Amount = total.Amount + line.Amount,
            };
        }
        return result;
    }

    private static string? PaymentId(string? billKey)
    {
        if (billKey is null) return null;
        var separator = billKey.LastIndexOf(':');
        return separator > 0 ? billKey[..separator] : null;
    }

    private static List<string> Assumptions(CashFlowForecastResult result, decimal incomeThisCycle)
    {
        var assumptions = new List<string>
        {
            "Starts from today's real bucket balances and takes every upcoming recurring bill and loan instalment; paused bills are left out.",
            "Entries already recorded with a later date count on that date, not in today's balances.",
            incomeThisCycle > 0m
                ? "Income recorded this cycle is already in today's balances, so the current cycle receives no more."
                : "No income is recorded this cycle and none is assumed for it; add it as a what-if if it is still to come.",
            "heldForCommitments assumes each commitment is set aside at its own pace; closing balances still include that money.",
            "Money put into Stability repays what is owed to it. The app never moves money there by itself."
        };
        assumptions.Add(result.IncomeKnown
            ? "Income lands on each payday and is split by the allocation settings, stopping at the Stability target."
            : "No income was assumed for future cycles, so later balances show bills only.");
        if (!result.EverydaySpendingIncluded)
            assumptions.Add("Everyday spending beyond bills is not included.");
        return assumptions;
    }
}
