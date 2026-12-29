using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class TransactionPersistenceService
{
    // Commitments can be funded from any of the four buckets, so a write that takes money out of
    // any of them waits for commitment funding and completion. Checking only Essentials and Rewards
    // left a Growth or Stability spend free to land between a completion's coverage check and its
    // save, so both could use the same money.
    private static bool ReducesCommitmentBacking(Transaction transaction) =>
        SavingsGoalFundingBucket.Values.Any(bucket =>
            CategoryAttributionService.GetCategoryAmount(transaction, bucket) < 0m);

    private static bool ReducesCommitmentBacking(Transaction current, Transaction proposed) =>
        IsIncomeLedgerCategory(current.LedgerCategory)
        || SavingsGoalFundingBucket.Values.Any(bucket =>
            CategoryAttributionService.GetCategoryAmount(proposed, bucket)
                < CategoryAttributionService.GetCategoryAmount(current, bucket));

    private static bool RemovingReducesCommitmentBacking(Transaction transaction) =>
        IsIncomeLedgerCategory(transaction.LedgerCategory)
        || SavingsGoalFundingBucket.Values.Any(bucket =>
            CategoryAttributionService.GetCategoryAmount(transaction, bucket) > 0m);

    // Legacy claims may only retain the reverse link from the reward.
    private static bool MayRestoreWishlistClaim(Transaction transaction) =>
        transaction.WishlistItemId.HasValue
        || string.Equals(transaction.LedgerCategory, "Rewards", StringComparison.OrdinalIgnoreCase) && transaction.Amount < 0m;

    private sealed class NoOpPoolLock : IAsyncDisposable
    {
        public static readonly NoOpPoolLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task<IAsyncDisposable> AcquireRecurringLocksAsync(
        IEnumerable<string?> recurringPaymentIds,
        CancellationToken cancellationToken)
    {
        var leases = new List<IAsyncDisposable>();
        try
        {
            foreach (var paymentId in recurringPaymentIds
                         .Where(id => !string.IsNullOrWhiteSpace(id))
                         .Select(id => id!)
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(id => id, StringComparer.Ordinal))
            {
                leases.Add(await _recurringPaymentMutationLock.AcquireAsync(paymentId, cancellationToken));
            }
            return new CompositeLease(leases);
        }
        catch
        {
            for (var i = leases.Count - 1; i >= 0; i--) await leases[i].DisposeAsync();
            throw;
        }
    }

    private async Task<bool> IsLoanRepaymentActionTransactionAsync(
        string transactionId,
        CancellationToken cancellationToken) =>
        (await LoanRepaymentActionTransactionIdsAsync(cancellationToken)).Contains(transactionId);

    private async Task<HashSet<string>> LoanRepaymentActionTransactionIdsAsync(CancellationToken cancellationToken)
    {
        var values = await _context.LoanRepaymentActions.AsNoTracking()
            .Select(action => action.TransactionIds)
            .ToListAsync(cancellationToken);
        return values
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.Ordinal);
    }

    private sealed class CompositeLease(IReadOnlyList<IAsyncDisposable> leases) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            for (var i = leases.Count - 1; i >= 0; i--) await leases[i].DisposeAsync();
        }
    }
}
