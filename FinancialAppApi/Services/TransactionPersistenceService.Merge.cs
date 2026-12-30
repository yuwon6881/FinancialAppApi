using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services;

public partial class TransactionPersistenceService
{
    /// <summary>
    /// An edit is sent as the whole entry, so one made on a phone that was offline used to put every
    /// other field back to what that phone had last seen, undoing a change made on the web meanwhile.
    /// What the edit did not touch is taken from the entry as it is now.
    /// <para>
    /// Category, bucket and accounts only make sense together, and with the direction of the amount,
    /// so they are kept or replaced as one.
    /// </para>
    /// </summary>
    private static TransactionMutationRequest KeepChangesMadeElsewhere(
        TransactionMutationRequest request,
        TransactionMutationRequest seen,
        Transaction current)
    {
        if (!ObfuscationHelper.TryDeobfuscate(request.Amount, out var amount)
            || !ObfuscationHelper.TryDeobfuscate(seen.Amount, out var seenAmount)) return request;

        var merged = request;
        if (request.Date == seen.Date)
            merged = merged with { Date = TransactionDate.ToDateOnly(current.Date).ToString("yyyy-MM-dd") };
        if (request.Description == seen.Description)
            merged = merged with { Description = current.Description };

        var samePlace = Math.Sign(amount) == Math.Sign(seenAmount)
            && SameText(request.Category, seen.Category)
            && SameText(request.LedgerCategory, seen.LedgerCategory)
            && SameText(request.AccountId, seen.AccountId)
            && SameText(request.CounterAccountId, seen.CounterAccountId);
        // A salary asks for an account per bucket, which an entry that was none does not carry.
        var canTakePlace = Math.Sign(current.Amount) == Math.Sign(amount)
            && (!IsIncomeLedgerCategory(current.LedgerCategory) || request.SplitAccountIds is not null);
        if (samePlace && canTakePlace)
        {
            merged = merged with
            {
                Category = current.Category,
                LedgerCategory = current.LedgerCategory,
                AccountId = current.AccountId,
                CounterAccountId = current.CounterAccountId,
            };
            // Left out, each of these keeps its recorded answer.
            if (request.StabilityReloadIntent == seen.StabilityReloadIntent
                && request.StabilityRepaymentCycles == seen.StabilityRepaymentCycles)
                merged = merged with { StabilityReloadIntent = null, StabilityRepaymentCycles = null };
            if (request.StabilityRecoveryTopUpAmount == seen.StabilityRecoveryTopUpAmount)
                merged = merged with { StabilityRecoveryTopUpAmount = null };
        }
        if (amount == seenAmount && Math.Sign(current.Amount) == Math.Sign(amount))
            merged = merged with { Amount = ObfuscationHelper.Obfuscate(current.Amount) };
        if (request.PostsNextStatement == seen.PostsNextStatement)
            merged = merged with { PostsNextStatement = null };
        return merged;

        static bool SameText(string? left, string? right) =>
            string.Equals(left?.Trim() ?? "", right?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
