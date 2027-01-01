using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class TransactionPersistenceService
{
    /// <summary>
    /// Records a list in order and stops at the first entry it has to refuse. What came before that
    /// one stays recorded: the client knows it does, and every id can be sent again safely.
    /// </summary>
    public async Task<(TransactionMutationStatus Status, List<Transaction> Transactions, string? Message, string? Code, int? FailedIndex, IReadOnlyList<string>? MissingBuckets)> CreateTransactionsAsync(
        IReadOnlyList<TransactionMutationRequest> requests,
        CancellationToken cancellationToken = default)
    {
        var created = new List<Transaction>(requests.Count);
        var index = 0;
        while (index < requests.Count)
        {
            var run = requests.Skip(index).TakeWhile(IsOrdinaryEntry).ToList();
            // A salary, a bill payment or a reward claim reads what the entries before it changed,
            // so each of those is recorded on its own, in its place in the list.
            var outcome = run.Count > 1
                ? await CreateOrdinaryEntriesAsync(run, cancellationToken)
                : await CreateOneByOneAsync([requests[index]], cancellationToken);
            created.AddRange(outcome.Recorded);
            index += outcome.Handled;
            if (outcome.Refusal is { } refusal)
            {
                return (refusal.Status, [], refusal.Message, refusal.Code, index, refusal.MissingBuckets);
            }
        }
        return (TransactionMutationStatus.Created, created, null, null, null, null);
    }

    /// <summary>
    /// An entry that only adds itself to the ledger: it settles no bill, claims no reward and splits
    /// into no bucket rows. Each such entry needs the same few reads, so a run of them shares one set.
    /// </summary>
    private static bool IsOrdinaryEntry(TransactionMutationRequest request) =>
        !string.IsNullOrWhiteSpace(request.Id)
        && string.IsNullOrWhiteSpace(request.RecurringPaymentId)
        && string.IsNullOrWhiteSpace(request.RecurringOccurrenceDate)
        && !request.WishlistItemId.HasValue
        && !IsIncomeLedgerCategory(request.LedgerCategory?.Trim());

    private async Task<(List<Transaction> Recorded, int Handled, TransactionMutationResult? Refusal)> CreateOneByOneAsync(
        IReadOnlyList<TransactionMutationRequest> requests,
        CancellationToken cancellationToken)
    {
        var recorded = new List<Transaction>(requests.Count);
        for (var i = 0; i < requests.Count; i++)
        {
            var result = await CreateTransactionAsync(requests[i], cancellationToken);
            if (result.Status is not (TransactionMutationStatus.Created or TransactionMutationStatus.Existing))
            {
                return (recorded, i, result);
            }
            if (result.Transaction != null) recorded.Add(result.Transaction);
        }
        return (recorded, requests.Count, null);
    }

    /// <summary>
    /// The same checks as <see cref="CreateTransactionAsync"/>, in the same order for each entry, with
    /// one read for the whole run where that makes one per entry, and one save. Recorded entries come
    /// back in order; with a refusal they are the ones before it.
    /// </summary>
    private async Task<(List<Transaction> Recorded, int Handled, TransactionMutationResult? Refusal)> CreateOrdinaryEntriesAsync(
        IReadOnlyList<TransactionMutationRequest> requests,
        CancellationToken cancellationToken)
    {
        var ids = requests.Select(request => request.Id!).Distinct(StringComparer.Ordinal).ToList();
        var byId = await _context.Transactions
            .Where(transaction => ids.Contains(transaction.Id))
            .ToDictionaryAsync(transaction => transaction.Id, StringComparer.Ordinal, cancellationToken);
        var knownCategories = await ExistingCategoryNamesAsync(requests, cancellationToken);

        var outcome = new List<Transaction>(requests.Count);
        var added = new List<(Transaction Transaction, TransactionMutationRequest Request, int Index)>(requests.Count);
        TransactionMutationResult? refusal = null;
        foreach (var request in requests)
        {
            // Already in the ledger, or earlier in this list: answered with what is recorded.
            if (!byId.TryGetValue(request.Id!, out var transaction))
            {
                if (!CategoryIsKnown(request.Category, knownCategories))
                {
                    refusal = InvalidCategory(request.Category);
                    break;
                }
                (transaction, _, refusal) = BuildTransaction(request);
                if (transaction is null) break;
                byId[transaction.Id] = transaction;
                added.Add((transaction, request, outcome.Count));
            }
            outcome.Add(transaction);
        }

        // Taken before the accounts are read and held until the entries are saved, as for one entry.
        await using var poolLock = added.Any(entry => ReducesCommitmentBacking(entry.Transaction))
            ? await _sharedPoolMutationLock.AcquireAsync(cancellationToken)
            : NoOpPoolLock.Instance;

        var accounts = await LoadReferencedAccountsAsync(added.Select(entry => entry.Transaction), cancellationToken);
        for (var i = 0; i < added.Count; i++)
        {
            var (transaction, request, position) = added[i];
            if (ValidateAccountReferences(transaction, accounts) is { } invalidAccount)
            {
                refusal = invalidAccount;
                outcome.RemoveRange(position, outcome.Count - position);
                added.RemoveRange(i, added.Count - i);
                break;
            }
            transaction.PostsNextStatement = ResolvePostsNextStatement(
                request.PostsNextStatement ?? false, transaction, accounts);
        }
        if (added.Count == 0) return (outcome, outcome.Count, refusal);

        var addedIds = added.Select(entry => entry.Transaction.Id).ToList();
        var documentsToRelink = await _context.VaultDocuments
            .Where(document => document.DetachedFromTransactionId != null
                && addedIds.Contains(document.DetachedFromTransactionId)
                && document.TransactionId == null)
            .ToListAsync(cancellationToken);
        foreach (var document in documentsToRelink)
        {
            document.TransactionId = document.DetachedFromTransactionId;
            document.DetachedFromTransactionId = null;
        }
        _context.Transactions.AddRange(added.Select(entry => entry.Transaction));

        try
        {
            await SaveAndInvalidateCycleBalancesAsync(added.Min(entry => entry.Transaction.Date), cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another window sent some of the same entries at the same moment, and nothing of this run
            // was saved. One by one, each either finds the recorded entry or records its own.
            _context.ChangeTracker.Clear();
            var retried = await CreateOneByOneAsync(requests.Take(outcome.Count).ToList(), cancellationToken);
            return (retried.Recorded, retried.Handled, retried.Refusal ?? refusal);
        }
        return (outcome, outcome.Count, refusal);
    }

    private async Task<HashSet<string>> ExistingCategoryNamesAsync(
        IEnumerable<TransactionMutationRequest> requests,
        CancellationToken cancellationToken)
    {
        var names = requests
            .Where(request => !string.IsNullOrWhiteSpace(request.Category))
            .Select(request => request.Category.Trim().ToLower())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var existing = await _context.TransactionCategories
            .Where(category => names.Contains(category.Name.ToLower()))
            .Select(category => category.Name.ToLower())
            .ToListAsync(cancellationToken);
        return existing.ToHashSet(StringComparer.Ordinal);
    }

    private static bool CategoryIsKnown(string category, IReadOnlySet<string> knownCategories) =>
        !string.IsNullOrWhiteSpace(category)
        && (TransactionCategoryService.IsReservedName(category) || knownCategories.Contains(category.Trim().ToLower()));
}
