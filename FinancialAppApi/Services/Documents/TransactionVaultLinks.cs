using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Documents;

internal static class TransactionVaultLinks
{
    private const string SplitMarker = "-split-";

    public static Task DetachAsync(AppDbContext context, string transactionId, CancellationToken cancellationToken) =>
        DetachAsync(context, [transactionId], cancellationToken);

    /// <summary>
    /// Detaches every document filed under these transactions or under the Income Auto-Split rows
    /// that are removed with them. A split row cannot be restored on its own, so its document
    /// remembers the parent, which is the id a restore recreates.
    /// </summary>
    public static async Task DetachAsync(
        AppDbContext context,
        IReadOnlyCollection<string> transactionIds,
        CancellationToken cancellationToken)
    {
        var documents = await context.VaultDocuments
            .Where(document => document.TransactionId != null
                && (transactionIds.Contains(document.TransactionId) || document.TransactionId.Contains(SplitMarker)))
            .ToListAsync(cancellationToken);
        foreach (var document in documents)
        {
            var remembered = transactionIds.Contains(document.TransactionId!)
                ? document.TransactionId!
                : ParentTransactionId(document.TransactionId!);
            if (!transactionIds.Contains(remembered)) continue;
            document.TransactionId = null;
            document.DetachedFromTransactionId = remembered;
        }
    }

    /// <summary>Gives a transaction recreated under its old id back the documents its delete detached.</summary>
    public static async Task RelinkAsync(AppDbContext context, string transactionId, CancellationToken cancellationToken)
    {
        var documents = await context.VaultDocuments
            .Where(document => document.DetachedFromTransactionId == transactionId && document.TransactionId == null)
            .ToListAsync(cancellationToken);
        foreach (var document in documents)
        {
            document.TransactionId = transactionId;
            document.DetachedFromTransactionId = null;
        }
    }

    private static string ParentTransactionId(string id)
    {
        var splitIndex = id.IndexOf(SplitMarker, StringComparison.Ordinal);
        return splitIndex < 0 ? id : id[..splitIndex];
    }
}
