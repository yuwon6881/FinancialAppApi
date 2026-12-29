using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class TransactionPersistenceService
{
    /// <summary>
    /// The settings and fund balance an income split is resolved against.
    /// </summary>
    private sealed record IncomeSplitContext(
        FinancialSetting? Setting,
        Stability.StabilityState? State,
        Stability.StabilityPlanSnapshot? Plan,
        bool PreserveHistoricalRecovery = false,
        // The top-up the salary already holds in this cycle: money the fund has, not a new request.
        decimal HeldTopUp = 0m);

    private static bool IsIncomeLedgerCategory(string? ledgerCategory) =>
        string.Equals(ledgerCategory, "Income", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrEmpty(ledgerCategory)
            && ledgerCategory.StartsWith("IncomeSplit:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Loads what an income split needs, doing all of its I/O up front.
    /// <para>
    /// Callers MUST invoke this before staging any change on the context. Reading the fund balance
    /// goes through <c>GetOpeningBalanceAsync</c>, which can rebuild the cycle-balance cache and
    /// call <c>SaveChangesAsync</c> -- with edits already staged that would commit them early, and
    /// outside the transaction <c>SaveAndInvalidateCycleBalancesAsync</c> opens.
    /// </para>
    /// </summary>
    private async Task<IncomeSplitContext> LoadIncomeSplitContextAsync(
        string? ledgerCategory,
        DateOnly transactionDate,
        DateTime postedAt,
        string transactionId,
        bool preserveHistoricalRecovery,
        decimal heldTopUp,
        CancellationToken cancellationToken)
    {
        if (!IsIncomeLedgerCategory(ledgerCategory)) return new IncomeSplitContext(null, null, null);

        var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
        if (setting == null) return new IncomeSplitContext(null, null, null);

        // Excludes this transaction's own earlier contribution, so re-saving a salary is measured
        // against the fund without itself rather than on top of it.
        var state = await _stabilityRecoveryService.GetStabilityStateAsync(
            setting, transactionDate, transactionId, cancellationToken);
        var plan = Stability.StabilityPlanRevisionService.At(
            await _stabilityPlanRevisionService.GetAsync(setting, cancellationToken), postedAt);
        // The target is part of the plan too, so it comes from the same posting time as the shares
        // and the redirect rather than from the day the salary is dated.
        return new IncomeSplitContext(
            setting, state with { Target = plan.TargetStabilityFund }, plan, preserveHistoricalRecovery, heldTopUp);
    }

    private static string ResolveIncomeSplitSpec(Transaction transaction, IncomeSplitContext context)
    {
        var isPlainIncome = string.Equals(transaction.LedgerCategory, "Income", StringComparison.OrdinalIgnoreCase);
        var isProposedSplit = !string.IsNullOrEmpty(transaction.LedgerCategory)
            && transaction.LedgerCategory.StartsWith("IncomeSplit:", StringComparison.OrdinalIgnoreCase);
        if (!isPlainIncome && !isProposedSplit) return "";

        var setting = context.Setting;
        var state = context.State;
        // One coherent plan: the shares and redirect in force when the salary was posted. A
        // revision that predates recording the other three keeps its Stability share exactly and
        // scales today's other three around it rather than letting normalisation shift every bucket.
        var shares = setting == null ? null : PlanShares(setting, context.Plan);

        // Plain "Income" is the only branch that needs settings -- it has no percentages of its own
        // to fall back on. A proposed split carries its own and must still save without a settings
        // row, which is how it behaved before the cap moved server-side.
        if (setting == null && isPlainIncome) return "";

        if (isPlainIncome)
        {
            // Every caller gets the target cap here, not just the web form. It used to be enforced
            // client-side only, so AI ledger drafts, recurring settlement and any outbox replay
            // whose balance had gone stale applied raw percentages and sailed past the target.
            var requestedTopUp = Math.Max(0m, transaction.StabilityRecoveryTopUpAmount ?? 0m);
            if (context.PreserveHistoricalRecovery && requestedTopUp > 0m)
            {
                return Stability.IncomeSplitPlanner.Resolve(
                    transaction.Amount,
                    shares!.Essentials,
                    shares.Growth,
                    shares.Stability,
                    shares.Rewards,
                    stabilityBalance: 0m,
                    stabilityTarget: 0m,
                    stabilityOverflowRedirect: Stability.StabilityPlanRevisionService.RedirectAt(setting!, context.Plan),
                    requestedTopUp: requestedTopUp).ToSpecString();
            }
            var maximumTopUp = MaximumRecoveryTopUp(transaction, setting!, state!, context);
            var appliedTopUp = Math.Min(requestedTopUp, maximumTopUp);
            // New salaries always record the explicit answer, including zero. Leaving ordinary
            // salary as legacy-null lets a later allocation change reinterpret it as repayment.
            transaction.StabilityRecoveryTopUpAmount = appliedTopUp;
            return Stability.IncomeSplitPlanner.Resolve(
                transaction.Amount,
                shares!.Essentials,
                shares.Growth,
                shares.Stability,
                shares.Rewards,
                state!.CurrentBalance,
                state.Target,
                Stability.StabilityPlanRevisionService.RedirectAt(setting!, context.Plan),
                requestedTopUp: appliedTopUp).ToSpecString();
        }

        var proposedSpec = transaction.LedgerCategory!["IncomeSplit:".Length..];
        transaction.LedgerCategory = "Income";
        if (!Stability.IncomeSplitSpec.TryParseSpecString(proposedSpec, out var proposed))
        {
            return "";
        }

        // Clamped, never rejected: a proposal can arrive from an offline replay whose balance moved
        // before the queue drained, and rejecting it would fail a salary the user cannot re-enter.
        // The excess lands wherever StabilityOverflowRedirect points, which is that setting's job.
        if (setting == null || state == null)
        {
            var (fallback, _) = Stability.IncomeSplitPlanner.ClampProposed(
                proposed, transaction.Amount, 0m, 0m,
                setting == null ? null : Stability.StabilityPlanRevisionService.RedirectAt(setting, context.Plan));
            return fallback.ToSpecString();
        }

        var baselineStability = shares!.Stability;
        var proposedTopUp = transaction.StabilityRecoveryTopUpAmount
            ?? Math.Max(0m, transaction.Amount * (proposed.Stability - baselineStability));
        var applied = Math.Min(proposedTopUp, MaximumRecoveryTopUp(transaction, setting, state, context));
        transaction.StabilityRecoveryTopUpAmount = applied;
        return Stability.IncomeSplitPlanner.Resolve(
            transaction.Amount,
            shares.Essentials,
            shares.Growth,
            shares.Stability,
            shares.Rewards,
            state.CurrentBalance,
            state.Target,
            Stability.StabilityPlanRevisionService.RedirectAt(setting, context.Plan),
            applied).ToSpecString();
    }

    private static decimal MaximumRecoveryTopUp(
        Transaction salary,
        FinancialSetting setting,
        Stability.StabilityState state,
        IncomeSplitContext context)
    {
        if (salary.Amount <= 0m) return 0m;
        var shares = PlanShares(setting, context.Plan);
        var normalStability = salary.Amount * shares.Stability;
        var targetRoomAfterNormal = state.Target > 0m
            ? Math.Max(0m, state.Target - state.CurrentBalance - normalStability)
            : decimal.MaxValue;
        var otherShare = shares.Essentials + shares.Growth + shares.Rewards;
        // Bucket rows are whole cents, so the share counts for no more than its whole cents here.
        var postedStability = Math.Floor(normalStability * 100m) / 100m;
        return Stability.StabilityReloadLedger.LargestTopUp(
            state.Position,
            new Stability.ReloadMovement(
                TransactionDate.ToDateOnly(salary.Date),
                postedStability,
                postedStability,
                Marked: false,
                salary.Id,
                DateTime.SpecifyKind(salary.PostedAt, DateTimeKind.Utc)),
            ceiling: Math.Min(targetRoomAfterNormal, salary.Amount * otherShare),
            held: context.HeldTopUp);
    }

    private static Stability.IncomeSplitSpec PlanShares(
        FinancialSetting setting,
        Stability.StabilityPlanSnapshot? plan) =>
        Stability.StabilityPlanRevisionService.SharesAt(setting, plan);

    private static bool TryDecodeRecoveryTopUp(string? encoded, out decimal? value)
    {
        value = null;
        if (encoded == null) return true;
        if (!ObfuscationHelper.TryDeobfuscate(encoded, out var decoded) || decoded < 0m) return false;
        var rounded = Math.Round(decoded, 2, MidpointRounding.AwayFromZero);
        if (rounded > FinancialConstants.MaxMoneyAmount) return false;
        value = rounded;
        return true;
    }

    private async Task AddIncomeSplitTransactionsAsync(
        Transaction transaction,
        string splitSpec,
        IReadOnlyDictionary<string, string>? splitAccountIds,
        CancellationToken cancellationToken)
    {
        if (!IsIncomeLedgerCategory(transaction.LedgerCategory)) return;
        // The parent becomes a persisted Income row, which has no bucket leg. Every generated
        // child receives its account from the explicit four-bucket placement map.
        transaction.AccountId = null;
        transaction.CounterAccountId = null;

        if (string.IsNullOrEmpty(splitSpec)) return;

        var parts = splitSpec.Split(',');
        if (parts.Length != 4) return;

        var categories = FinancialConstants.BudgetCategories;
        var percentages = new decimal[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!decimal.TryParse(
                    parts[i],
                    System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out percentages[i]) || percentages[i] < 0)
            {
                return;
            }
        }

        if (percentages.Sum() <= 0) return;

        // Allocate in integer cents using the largest-remainder method. Rounding each bucket
        // independently can make the generated rows differ from the salary by one or more cents.
        var finalCents = Stability.IncomeSplitPlanner.AllocateCents(decimal.ToInt64(transaction.Amount * 100m), percentages);

        for (var i = 0; i < finalCents.Length; i++)
        {
            if (finalCents[i] <= 0) continue;
            var bucket = categories[i];

            var split = new Transaction
            {
                Id = $"{transaction.Id}-split-{bucket}",
                Date = transaction.Date,
                PostedAt = transaction.PostedAt,
                Description = $"[Split: {bucket}] {transaction.Description}",
                Category = "Transfer",
                LedgerCategory = $"Transfer:Income->{bucket}",
                Amount = finalCents[i] / 100m,
                ExcludeFromAutocomplete = true,
                AccountId = splitAccountIds![bucket].Trim(),
            };
            _context.Transactions.Add(split);
        }
    }

    private async Task<TransactionMutationResult?> ValidateIncomeSplitAccountIdsAsync(
        string ledgerCategory,
        IReadOnlyDictionary<string, string>? splitAccountIds,
        CancellationToken cancellationToken)
    {
        if (!IsIncomeLedgerCategory(ledgerCategory)) return null;

        var missingBuckets = FinancialConstants.BudgetCategories
            .Where(bucket => splitAccountIds is null
                || !splitAccountIds.TryGetValue(bucket, out var accountId)
                || string.IsNullOrWhiteSpace(accountId))
            .ToArray();
        if (missingBuckets.Length > 0)
            return InvalidAccount(
                "Choose an open account for every income bucket.",
                code: "ledger_account_required",
                missingBuckets: missingBuckets);

        var requested = FinancialConstants.BudgetCategories
            .Select(bucket => splitAccountIds![bucket].Trim())
            .ToArray();
        var rows = await _context.LedgerAccounts
            .AsNoTracking()
            .Where(account => requested.Contains(account.Id))
            .ToListAsync(cancellationToken);
        var invalidBuckets = FinancialConstants.BudgetCategories
            .Where(bucket =>
            {
                var accountId = splitAccountIds![bucket].Trim();
                var account = rows.FirstOrDefault(row => row.Id == accountId);
                return account is null
                    || account.IsArchived
                    || !account.Bucket.Equals(bucket, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
        if (invalidBuckets.Length > 0)
            return InvalidAccount(
                "Each income split must use an open account in its matching bucket.",
                code: "ledger_account_invalid",
                missingBuckets: invalidBuckets);

        return null;
    }
}
