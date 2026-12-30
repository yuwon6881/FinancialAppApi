using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Accounts;

public sealed partial class LedgerAccountService
{
    public async Task<LedgerAccountReconcileResult> ReconcileAsync(
        LedgerAccountReconcileRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!FinancialConstants.BudgetCategories.Contains(request.Bucket, StringComparer.OrdinalIgnoreCase))
            return new(LedgerAccountMutationStatus.Invalid, "Choose a valid ledger bucket.");
        if (string.IsNullOrWhiteSpace(request.OperationId) || request.OperationId.Trim().Length > 60)
            return new(LedgerAccountMutationStatus.Invalid, "The reconciliation operation id is invalid.");
        if (request.Description?.Trim().Length > 100)
            return new(LedgerAccountMutationStatus.Invalid, "The balance adjustment description is too long.");
        if (request.Targets is null || request.Targets.Count == 0)
            return new(LedgerAccountMutationStatus.Invalid, "At least one account target is required.");
        if (request.Targets.Any(target => target.Kind is not null && !LedgerAccountKind.IsValid(target.Kind)))
            return new(LedgerAccountMutationStatus.Invalid, "Choose a valid account kind for every row.");

        var bucket = FinancialConstants.BudgetCategories.First(value =>
            value.Equals(request.Bucket, StringComparison.OrdinalIgnoreCase));
        var userId = _context.RequireCurrentUserId();
        var operationKey = SanitizeOperationId(request.OperationId);
        var targets = request.Targets
            .Select(target => target with
            {
                Id = string.IsNullOrWhiteSpace(target.Id) ? null : target.Id.Trim(),
                Name = target.Name.Trim(),
                Kind = target.Kind is null ? null : LedgerAccountKind.Normalize(target.Kind),
                ExpectedCurrent = RoundMoney(target.ExpectedCurrent),
                Target = RoundMoney(target.Target),
            })
            .ToList();
        if (targets.Count == 0 || targets.Any(target => string.IsNullOrWhiteSpace(target.Name)))
            return new(LedgerAccountMutationStatus.Invalid, "Every account row needs a name.");
        if (targets.Any(target => target.Name.Length > FinancialConstants.MaxNameLength))
            return new(LedgerAccountMutationStatus.Invalid, NameMessage);
        if (targets.Select(target => target.Name.ToLowerInvariant()).Distinct().Count() != targets.Count)
            return new(LedgerAccountMutationStatus.Invalid, "Account names must be unique.");
        // Only a card may be set below zero, and its kind may come from the stored account, so the
        // sign is checked again once each row has resolved to an account. An existing non-card
        // account that already sits below zero may stay untouched while reconciling another account.
        if (targets.Any(target => target.Target < 0m
            && target.Kind is not null
            && !LedgerAccountKind.IsCreditCard(target.Kind)
            && (target.Id is null || !NearlyEqual(target.ExpectedCurrent, target.Target))))
            return new(LedgerAccountMutationStatus.Invalid, NegativeBalanceMessage);
        if (targets.Any(target => target.Target > FinancialConstants.MaxMoneyAmount || target.Target < -FinancialConstants.MaxMoneyAmount))
            return new(LedgerAccountMutationStatus.Invalid, $"Target balance cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.");
        if (targets.Any(target => !LedgerAccountKind.IsAllowedInBucket(target.Kind, bucket)))
            return new(LedgerAccountMutationStatus.Invalid, CreditCardBucketMessage);
        var limitError = targets
            .Select(target => ValidateCreditLimit(target.Kind ?? LedgerAccountKind.CreditCard, target.CreditLimit, target.HasCreditLimit))
            .FirstOrDefault(message => message is not null);
        if (limitError is not null)
            return new(LedgerAccountMutationStatus.Invalid, limitError);
        if (targets.Where(target => target.Id is not null)
            .GroupBy(target => target.Id!, StringComparer.Ordinal)
            .Any(group => group.Count() > 1))
            return new(LedgerAccountMutationStatus.Invalid, "An account cannot appear more than once.");
        if (request.ExpectedCommitted is < 0m)
            return new(LedgerAccountMutationStatus.Invalid, "The committed amount cannot be negative.");

        await using var poolLease = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            _context.ChangeTracker.Clear();
            await using var databaseTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var accounts = await _context.LedgerAccounts.ToListAsync(cancellationToken);
                var bucketAccounts = accounts.Where(account => account.Bucket.Equals(bucket, StringComparison.OrdinalIgnoreCase)).ToList();
                var operationTransactionIds = Enumerable.Range(0, targets.Count)
                    .Select(index => $"reconcile-{operationKey}-adjustment-{index}")
                    .ToArray();
                var existingOperationTransactions = await _context.Transactions
                    .Where(transaction => transaction.UserId == userId && operationTransactionIds.Contains(transaction.Id))
                    .ToListAsync(cancellationToken);
                if (existingOperationTransactions.Count > 0)
                {
                    var existingAccounts = await GetAccountsAsync(cancellationToken);
                    await databaseTransaction.CommitAsync(cancellationToken);
                    var existingById = existingOperationTransactions.ToDictionary(transaction => transaction.Id);
                    return new(
                        LedgerAccountMutationStatus.Success,
                        Accounts: existingAccounts,
                        Transactions: operationTransactionIds
                            .Where(existingById.ContainsKey)
                            .Select(id => ToReconcileTransaction(existingById[id]))
                            .ToList());
                }
                var balances = await _balanceService.GetBalancesAsync(accounts, cancellationToken);
                var actualBucketTotal = RoundMoney(bucketAccounts.Sum(account => balances.GetValueOrDefault(account.Id)));
                if (!NearlyEqual(actualBucketTotal, request.ExpectedBucketTotal))
                    return await ConflictAsync(databaseTransaction, "The bucket changed while this setup was open.");

                foreach (var target in targets.Where(target => target.Id is not null))
                {
                    var existing = bucketAccounts.FirstOrDefault(account => account.Id == target.Id);
                    if (existing is null) continue;
                    var current = RoundMoney(balances.GetValueOrDefault(existing.Id));
                    if (!NearlyEqual(current, target.ExpectedCurrent))
                        return await ConflictAsync(databaseTransaction, "An account balance changed while this setup was open.");
                    if (target.ExpectedName is not null
                        && !string.Equals(existing.Name, target.ExpectedName.Trim(), StringComparison.Ordinal)
                        && !string.Equals(existing.Name, target.Name, StringComparison.Ordinal))
                        return await ConflictAsync(databaseTransaction, "An account changed while this setup was open. Refresh and try again.");
                    if (target.ExpectedKind is not null
                        && !string.Equals(existing.Kind, LedgerAccountKind.Normalize(target.ExpectedKind), StringComparison.Ordinal)
                        && !string.Equals(existing.Kind, target.Kind, StringComparison.Ordinal))
                        return await ConflictAsync(databaseTransaction, "An account changed while this setup was open. Refresh and try again.");
                    if (target.ExpectedIsArchived.HasValue && existing.IsArchived != target.ExpectedIsArchived.Value
                        && existing.IsArchived != target.IsArchived)
                        return await ConflictAsync(databaseTransaction, "An account changed while this setup was open. Refresh and try again.");
                    if (existing.IsArchived && !NearlyEqual(current, target.Target))
                        return await ConflictAsync(databaseTransaction, "Closed accounts cannot receive a new balance. Reopen the account first.");
                }

                var resolvedTargets = new List<LedgerAccountReconcileTarget>(targets.Count);
                foreach (var target in targets)
                {
                    if (accounts.Any(candidate => candidate.Bucket != bucket
                        && candidate.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase)))
                        return await ConflictAsync(databaseTransaction, "This account name is already in use.");

                    var existingById = target.Id is null
                        ? null
                        : accounts.FirstOrDefault(account => account.Id == target.Id);
                    if (target.Id is not null && existingById is not null
                        && !existingById.Bucket.Equals(bucket, StringComparison.OrdinalIgnoreCase))
                    {
                        return await ConflictAsync(databaseTransaction, "An account cannot be reconciled into another bucket.");
                    }
                    if (target.Id is not null && existingById is null
                        && await _context.LedgerAccounts
                            .IgnoreQueryFilters()
                            .AnyAsync(account => account.Id == target.Id && account.UserId != userId, cancellationToken))
                    {
                        return await ConflictAsync(databaseTransaction, "One of these account rows belongs to another user.");
                    }
                    LedgerAccount? account = target.Id is not null
                        ? bucketAccounts.FirstOrDefault(candidate => candidate.Id == target.Id)
                        : accounts.FirstOrDefault(candidate => candidate.UserId == userId
                            && candidate.Bucket.Equals(bucket, StringComparison.OrdinalIgnoreCase)
                            && candidate.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
                    var isNewAccount = account is null;
                    var wasCreditCard = account is not null && LedgerAccountKind.IsCreditCard(account.Kind);
                    var currentBalance = account is null ? 0m : RoundMoney(balances.GetValueOrDefault(account.Id));
                    if (account is null)
                    {
                        account = new LedgerAccount
                        {
                            Id = target.Id ?? $"acct-{Guid.NewGuid():N}",
                            Name = target.Name,
                            Bucket = bucket,
                            Kind = target.Kind ?? LedgerAccountKind.Other,
                            IsArchived = target.IsArchived,
                            CreatedAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow,
                        };
                        _context.LedgerAccounts.Add(account);
                        accounts.Add(account);
                        bucketAccounts.Add(account);
                    }
                    else
                    {
                        var wasArchived = account.IsArchived;
                        if (!wasArchived && target.IsArchived)
                        {
                            if (await _context.RecurringPayments.AnyAsync(
                                    payment => payment.AccountId == account.Id && payment.Active,
                                    cancellationToken))
                                return await ConflictAsync(databaseTransaction, "An active recurring payment uses this account. Reassign it before closing the account.");
                            if (LedgerAccountKind.IsCreditCard(target.Kind ?? account.Kind) && target.Target <= -0.005m)
                                return await ConflictAsync(databaseTransaction, "Pay off this card before closing it.");
                            // An overdrawn non-card may stay untouched while a sibling is corrected,
                            // but closing it would hide a shortfall the bucket still counts.
                            if (target.Target <= -0.005m)
                                return await ConflictAsync(databaseTransaction, NegativeAccountCloseMessage);
                        }
                        account.Name = target.Name;
                        if (target.Kind is not null) account.Kind = target.Kind;
                        account.IsArchived = target.IsArchived;
                        account.UpdatedAt = DateTime.UtcNow;
                    }
                    if (!LedgerAccountKind.IsCreditCard(account.Kind))
                    {
                        var leavesExistingNonCardUnchanged = !isNewAccount && !wasCreditCard && NearlyEqual(currentBalance, target.Target);
                        if (target.Target < 0m && !leavesExistingNonCardUnchanged)
                            return await InvalidAsync(databaseTransaction, NegativeBalanceMessage);
                        if (target.HasCreditLimit && target.CreditLimit is not null)
                            return await InvalidAsync(databaseTransaction, "Only a credit card can have a credit limit.");
                        account.CreditLimit = null;
                        account.StatementDay = null;
                    }
                    else
                    {
                        if (!LedgerAccountKind.IsAllowedInBucket(account.Kind, bucket))
                            return await InvalidAsync(databaseTransaction, CreditCardBucketMessage);
                        if (target.HasCreditLimit) account.CreditLimit = RoundLimit(target.CreditLimit);
                    }
                    resolvedTargets.Add(target with { Id = account.Id });
                }

                if (!bucketAccounts.Any(account => !account.IsArchived))
                    return await ConflictAsync(databaseTransaction, "Every bucket needs one open account.");

                var working = bucketAccounts.ToDictionary(
                    account => account.Id,
                    account => balances.GetValueOrDefault(account.Id));
                foreach (var target in resolvedTargets.Where(target => !balances.ContainsKey(target.Id!)))
                    working[target.Id!] = 0m;

                var nextBucketTotal = RoundMoney(working.Keys.Sum(id =>
                    resolvedTargets.FirstOrDefault(target => target.Id == id)?.Target ?? working[id]));
                // Every correction that takes money out of the bucket is held to this, whichever
                // editor sent it. One that leaves the total alone or raises it is let through even
                // while the bucket is already short, or a shortfall could never be put right.
                var takesMoneyOut = actualBucketTotal - nextBucketTotal >= 0.005m;
                if (request.ExpectedCommitted.HasValue
                    || (takesMoneyOut && await HoldsCommittedMoneyAsync(bucket, cancellationToken)))
                {
                    var actualCommitted = await new SavingsGoals.SavingsGoalService(
                            _context,
                            _cycleBalanceService,
                            _clock,
                            sharedPoolMutationLock: _sharedPoolMutationLock)
                        .GetCommittedTotalAsync(bucket, cancellationToken);
                    if (request.ExpectedCommitted.HasValue
                        && !NearlyEqual(actualCommitted, request.ExpectedCommitted.Value))
                        return await ConflictAsync(databaseTransaction, $"The amount committed in {bucket} changed while this editor was open.");

                    if (takesMoneyOut && actualCommitted - nextBucketTotal >= 0.005m)
                        return await ConflictAsync(databaseTransaction, $"{bucket} cannot go below what is committed to goals and bills.");
                }

                var createdTransactions = new List<LedgerAccountReconcileTransaction>();
                var adjustmentIndex = 0;
                foreach (var target in resolvedTargets)
                {
                    var difference = RoundMoney(target.Target - working.GetValueOrDefault(target.Id!));
                    if (NearlyEqual(difference, 0m)) continue;
                    if (Math.Abs(difference) > FinancialConstants.MaxMoneyAmount)
                        return await InvalidAsync(databaseTransaction, $"Balance adjustment cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.");

                    var adjustment = await AddOrGetAdjustmentAsync(
                        $"reconcile-{operationKey}-adjustment-{adjustmentIndex++}",
                        bucket,
                        request.Description,
                        target.Name,
                        difference,
                        target.Id!,
                        cancellationToken);
                    createdTransactions.Add(adjustment);
                    working[target.Id!] = RoundMoney(working.GetValueOrDefault(target.Id!) + difference);
                }

                await _context.SaveChangesAsync(cancellationToken);
                if (createdTransactions.Count > 0)
                {
                    var (year, month) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
                        _clock.Today, await GetCycleDayAsync(cancellationToken));
                    await _cycleBalanceService.InvalidateFromAsync(year, month, cancellationToken);
                }
                var finalAccounts = await GetAccountsAsync(cancellationToken);
                await databaseTransaction.CommitAsync(cancellationToken);
                return new LedgerAccountReconcileResult(
                    LedgerAccountMutationStatus.Success,
                    Accounts: finalAccounts,
                    Transactions: createdTransactions);
            }
            catch
            {
                await databaseTransaction.RollbackAsync(cancellationToken);
                throw;
            }
        });

    }

    // Rewards always holds bills and commitments aside, because rewards are claimed from what is
    // free. Another bucket does so once a commitment has set money aside in it.
    private async Task<bool> HoldsCommittedMoneyAsync(string bucket, CancellationToken cancellationToken) =>
        string.Equals(bucket, SavingsGoalFundingBucket.Rewards, StringComparison.OrdinalIgnoreCase)
        || await _context.SavingsGoals.AnyAsync(
            goal => goal.Status == SavingsGoalStatus.Active
                && goal.FundingBucket == bucket
                && goal.EarmarkedAmount > 0m,
            cancellationToken);

}
