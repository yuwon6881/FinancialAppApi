using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Documents;
using FinancialAppApi.Services.SavingsGoals;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public enum WishlistMutationStatus
{
    Success,
    IdMismatch,
    NotFound,
    NameRequired,
    PriceInvalid,
    DateInvalid,
    AlreadyPurchased,
    InvalidAccount,
    Conflict
}

public sealed record WishlistItemResult(
    WishlistMutationStatus Status,
    WishlistItem? Item = null,
    string? Message = null);

public sealed record WishlistPurchaseResult(
    WishlistMutationStatus Status,
    WishlistItem? Item = null,
    Transaction? Transaction = null,
    string? Message = null,
    string? Code = null,
    IReadOnlyList<string>? MissingBuckets = null);

public sealed record WishlistItemProjection(
    int Id,
    string Name,
    decimal Price,
    string Priority,
    bool IsPurchased,
    DateTime? PurchasedAt,
    string? PurchaseTransactionId,
    DateTime CreatedAt,
    bool IsActive);

public class WishlistService
{
    private readonly AppDbContext _context;
    private readonly CycleBalanceService _cycleBalanceService;
    private readonly SavingsGoalService _savingsGoalService;
    private readonly FinancialClock _financialClock;
    private readonly ISharedPoolMutationLock _sharedPoolMutationLock;

    public WishlistService(
        AppDbContext context,
        CycleBalanceService cycleBalanceService,
        SavingsGoalService savingsGoalService,
        FinancialClock? financialClock = null,
        ISharedPoolMutationLock? sharedPoolMutationLock = null)
    {
        _context = context;
        _cycleBalanceService = cycleBalanceService;
        _savingsGoalService = savingsGoalService;
        _financialClock = financialClock ?? FinancialClock.Utc;
        _sharedPoolMutationLock = sharedPoolMutationLock ?? new SharedPoolMutationLock(context);
    }

    public async Task<List<WishlistItemProjection>> GetWishlistAsync(CancellationToken cancellationToken = default)
    {
        // Read-only: the controller maps these to DTOs and never mutates them, so skip change
        // tracking.
        return await _context.WishlistItems
            .AsNoTracking()
            .OrderByDescending(w => w.IsActive)
            .ThenByDescending(w => w.CreatedAt)
            .Select(w => new WishlistItemProjection(
                w.Id,
                w.Name,
                w.Price,
                w.Priority,
                w.IsPurchased,
                w.PurchasedAt,
                w.PurchaseTransactionId,
                w.CreatedAt,
                w.IsActive
            ))
            .ToListAsync(cancellationToken);
    }

    public async Task<WishlistItemResult> CreateWishlistItemAsync(WishlistItem item, CancellationToken cancellationToken = default)
    {
        await using var poolLock = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        // Idempotency: the offline outbox may replay a create on retry (e.g. the write committed
        // but the response was lost). The int PK is server-generated, so dedupe on the client-supplied
        // key instead — returning the already-created row rather than inserting a duplicate.
        if (!string.IsNullOrWhiteSpace(item.ClientKey))
        {
            var existing = await _context.WishlistItems.FirstOrDefaultAsync(w => w.ClientKey == item.ClientKey, cancellationToken);
            if (existing != null)
            {
                return new WishlistItemResult(WishlistMutationStatus.Success, existing);
            }
        }

        var validation = ValidateItem(item);
        if (validation != null)
        {
            return validation;
        }

        // Undoing a delete adds the reward again, and the list is in the order they were added.
        var createdAt = item.CreatedAt.ToUniversalTime();
        item.CreatedAt = createdAt == default || createdAt > DateTime.UtcNow ? DateTime.UtcNow : createdAt;
        item.IsPurchased = false;
        item.PurchasedAt = null;
        item.PurchaseTransactionId = null;

        if (item.IsActive)
        {
            var activeItems = await _context.WishlistItems.Where(w => w.IsActive).ToListAsync(cancellationToken);
            foreach (var activeItem in activeItems)
            {
                activeItem.IsActive = false;
            }
        }
        else
        {
            var hasFocusedOpenItem = await _context.WishlistItems
                .AnyAsync(candidate => candidate.IsActive && !candidate.IsPurchased, cancellationToken);
            if (!hasFocusedOpenItem)
            {
                item.IsActive = true;
            }
        }

        _context.WishlistItems.Add(item);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            _context.Entry(item).State = EntityState.Detached;
            if (!string.IsNullOrWhiteSpace(item.ClientKey))
            {
                var replay = await _context.WishlistItems
                    .AsNoTracking()
                    .FirstOrDefaultAsync(candidate => candidate.ClientKey == item.ClientKey, cancellationToken);
                if (replay != null) return new WishlistItemResult(WishlistMutationStatus.Success, replay);
            }
            return new WishlistItemResult(
                WishlistMutationStatus.Conflict,
                Message: "Another reward became focused at the same time. Refresh and try again.");
        }

        return new WishlistItemResult(WishlistMutationStatus.Success, item);
    }

    /// <summary>
    /// Saves an edit. What it left as it was in <paramref name="seen"/>, the reward as the device had
    /// it, is taken from the reward as it is now. Undoing an edit that moved the focus here hands it
    /// back to <paramref name="focusReturnsTo"/>.
    /// </summary>
    public async Task<WishlistItemResult> UpdateWishlistItemAsync(
        int id,
        WishlistItem updatedItem,
        CancellationToken cancellationToken = default,
        WishlistItem? seen = null,
        int? focusReturnsTo = null)
    {
        if (id != updatedItem.Id)
        {
            return new WishlistItemResult(WishlistMutationStatus.IdMismatch, Message: "ID mismatch.");
        }

        await using var poolLock = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var item = await _context.WishlistItems.FindAsync([id], cancellationToken);
        if (item == null)
        {
            return new WishlistItemResult(WishlistMutationStatus.NotFound);
        }
        if (item.IsPurchased)
        {
            return new WishlistItemResult(
                WishlistMutationStatus.AlreadyPurchased,
                item,
                "A claimed reward cannot be edited. Undo its ledger claim first.");
        }
        if (seen != null)
        {
            EditMerge.KeepChangesMadeElsewhere(updatedItem, seen, item,
                [nameof(WishlistItem.Name)],
                [nameof(WishlistItem.Price)],
                [nameof(WishlistItem.Priority)],
                [nameof(WishlistItem.IsActive)]);
        }

        var validation = ValidateItem(updatedItem);
        if (validation != null)
        {
            return validation;
        }

        item.Name = updatedItem.Name;
        item.Price = updatedItem.Price;
        item.Priority = updatedItem.Priority;

        // Focus is a single selection rather than a nullable toggle. The focused item remains
        // focused until another open reward is explicitly selected.
        var focusMovesTo = updatedItem.IsActive && !item.IsActive
            ? item
            : !updatedItem.IsActive && item.IsActive && focusReturnsTo is { } returnsTo && returnsTo != id
                ? await _context.WishlistItems.FirstOrDefaultAsync(
                    candidate => candidate.Id == returnsTo && !candidate.IsPurchased, cancellationToken)
                : null;
        if (focusMovesTo != null)
        {
            var activeItems = await _context.WishlistItems.Where(w => w.IsActive).ToListAsync(cancellationToken);
            foreach (var activeItem in activeItems)
            {
                activeItem.IsActive = false;
            }
            focusMovesTo.IsActive = true;
        }

        try
        {
            await SaveMovingFocusAsync(focusMovesTo != null, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new WishlistItemResult(
                WishlistMutationStatus.Conflict,
                Message: "This reward changed while it was being edited. Refresh and try again.");
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            return new WishlistItemResult(
                WishlistMutationStatus.Conflict,
                Message: "Another reward became focused at the same time. Refresh and try again.");
        }
        return new WishlistItemResult(WishlistMutationStatus.Success, item);
    }

    private async Task SaveMovingFocusAsync(bool movesFocus, CancellationToken cancellationToken)
    {
        if (!movesFocus || !_context.Database.IsRelational())
        {
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            await ReleaseFocusAsync(cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Lets go of the focus before it is given to another reward. The database allows one focused
    /// reward and checks that row by row, and the rows are saved in id order, so moving the focus to
    /// an older reward met the newer one still focused and was refused.
    /// </summary>
    private async Task ReleaseFocusAsync(CancellationToken cancellationToken)
    {
        if (!_context.Database.IsRelational()) return;
        await _context.WishlistItems
            .Where(candidate => candidate.IsActive)
            .ExecuteUpdateAsync(set => set.SetProperty(candidate => candidate.IsActive, false), cancellationToken);
    }

    /// <summary>
    /// Deletes a reward and answers with it, so an Undo restores what was there. A claimed one takes
    /// its ledger entry along, which <paramref name="onlyIfOpen"/> refuses: the person deleting it
    /// had not heard of a claim made on another device.
    /// </summary>
    public async Task<WishlistItemResult> DeleteWishlistItemAsync(
        int id,
        CancellationToken cancellationToken = default,
        bool onlyIfOpen = false)
    {
        await using var poolLock = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var item = await _context.WishlistItems.FindAsync([id], cancellationToken);
        if (item == null)
        {
            return new WishlistItemResult(WishlistMutationStatus.NotFound);
        }

        if (onlyIfOpen && item.IsPurchased)
        {
            return new WishlistItemResult(
                WishlistMutationStatus.AlreadyPurchased,
                item,
                "This reward has been claimed since, so it was kept with its ledger entry.");
        }

        bool wasActive = item.IsActive;

        // A purchased item owns a ledger transaction (and possibly split rows). There is no
        // FK cascade from Transaction.WishlistItemId, so deleting the item alone would orphan
        // that transaction in the ledger. Remove it here to mirror UnpurchaseWishlistItemAsync,
        // otherwise undoing an add-then-purchase leaves the purchase record behind.
        var transaction = !string.IsNullOrWhiteSpace(item.PurchaseTransactionId)
            ? await _context.Transactions.FindAsync([item.PurchaseTransactionId], cancellationToken)
            : await _context.Transactions.FirstOrDefaultAsync(t => t.WishlistItemId == item.Id, cancellationToken);
        DateTime? affectedDate = transaction?.Date;
        if (transaction != null)
        {
            var splits = await _context.Transactions
                .Where(t => t.Id.StartsWith(transaction.Id + "-split-"))
                .ToListAsync(cancellationToken);
            _context.Transactions.RemoveRange(splits);
            await TransactionVaultLinks.DetachAsync(_context, transaction.Id, cancellationToken);
            _context.Transactions.Remove(transaction);
        }

        if (wasActive)
        {
            var nextItem = await _context.WishlistItems
                .Where(w => w.Id != item.Id && !w.IsPurchased)
                .OrderByDescending(w => w.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (nextItem != null)
            {
                var otherActiveItems = await _context.WishlistItems
                    .Where(w => w.IsActive && w.Id != nextItem.Id && w.Id != item.Id)
                    .ToListAsync(cancellationToken);
                foreach (var activeItem in otherActiveItems) activeItem.IsActive = false;
                nextItem.IsActive = true;
            }
        }

        _context.WishlistItems.Remove(item);

        async Task SaveDeleteAsync()
        {
            await _context.SaveChangesAsync(cancellationToken);
            if (affectedDate.HasValue)
            {
                var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
                if (setting != null)
                {
                    var (cycleYear, cycleMonthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
                        TransactionDate.ToDateOnly(affectedDate.Value),
                        setting.CycleDay);
                    await _cycleBalanceService.InvalidateFromAsync(cycleYear, cycleMonthIndex);
                }
            }
        }

        if (_context.Database.IsRelational())
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                await SaveDeleteAsync();
                await dbTransaction.CommitAsync(cancellationToken);
            });
        }
        else
        {
            await SaveDeleteAsync();
        }

        return new WishlistItemResult(WishlistMutationStatus.Success, item);
    }

    public async Task<WishlistPurchaseResult> PurchaseWishlistItemAsync(
        int id,
        DateTime? customDate = null,
        CancellationToken cancellationToken = default,
        string? transactionId = null,
        DateTime? postedAt = null,
        string? accountId = null)
    {
        await using var poolLock = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var item = await _context.WishlistItems.FindAsync([id], cancellationToken);
        if (item == null)
        {
            return new WishlistPurchaseResult(WishlistMutationStatus.NotFound);
        }
        if (item.IsPurchased)
        {
            var existingTransaction = !string.IsNullOrWhiteSpace(item.PurchaseTransactionId)
                ? await _context.Transactions.FindAsync([item.PurchaseTransactionId], cancellationToken)
                : await _context.Transactions.FirstOrDefaultAsync(
                    transaction => transaction.WishlistItemId == item.Id,
                    cancellationToken);
            return existingTransaction != null
                ? new WishlistPurchaseResult(WishlistMutationStatus.Success, item, existingTransaction)
                : new WishlistPurchaseResult(WishlistMutationStatus.AlreadyPurchased, Message: "Item is already purchased.");
        }

        var requestedAccountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim();
        if (requestedAccountId is null)
            return new WishlistPurchaseResult(
                WishlistMutationStatus.InvalidAccount,
                Message: "Choose an account for this reward claim.",
                Code: "ledger_account_required",
                MissingBuckets: ["Rewards"]);
        var account = await _context.LedgerAccounts.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == requestedAccountId, cancellationToken);
        if (account is null || account.IsArchived || !account.Bucket.Equals("Rewards", StringComparison.OrdinalIgnoreCase))
            return new WishlistPurchaseResult(
                WishlistMutationStatus.InvalidAccount,
                Message: "Choose an open account in the Rewards bucket.",
                Code: "ledger_account_invalid",
                MissingBuckets: ["Rewards"]);

        if (customDate.HasValue && DateOnly.FromDateTime(customDate.Value) > _financialClock.Today)
        {
            return new WishlistPurchaseResult(
                WishlistMutationStatus.DateInvalid,
                Message: "A wishlist claim date cannot be in the future.");
        }

        var poolSummary = await _savingsGoalService.GetPoolSummaryAsync(SavingsGoalFundingBucket.Rewards, cancellationToken);
        if (poolSummary.Unassigned < item.Price)
        {
            return new WishlistPurchaseResult(
                WishlistMutationStatus.PriceInvalid,
                Message: $"Insufficient free rewards to claim this item. Only {poolSummary.Unassigned:0.00} is unassigned.");
        }

        item.IsPurchased = true;
        var purchaseDate = customDate.HasValue ? TransactionDate.StartOfDate(TransactionDate.ToDateOnly(customDate.Value)) : TransactionDate.StartOfDate(_financialClock.Today);
        var purchasePostedAt = postedAt?.ToUniversalTime() ?? customDate ?? DateTime.UtcNow;
        // A claim recorded today for an earlier day was bought on that day, whenever it was posted.
        item.PurchasedAt = _financialClock.DateOf(purchasePostedAt) == TransactionDate.ToDateOnly(purchaseDate)
            ? purchasePostedAt
            : purchaseDate.AddHours(12);
        item.IsActive = false;

        var tx = new Transaction
        {
            Id = string.IsNullOrWhiteSpace(transactionId) ? Guid.NewGuid().ToString("N") : transactionId,
            Date = purchaseDate,
            PostedAt = purchasePostedAt,
            Description = $"Purchased: {item.Name} (Wish List)",
            Category = "Other",
            LedgerCategory = "Rewards",
            Amount = -item.Price,
            ExcludeFromAutocomplete = true,
            WishlistItemId = item.Id,
            AccountId = requestedAccountId,
        };

        // Restoring a deleted claim, and undoing an unclaim, both come back through here under the
        // original transaction id rather than through the ledger's own create.
        await TransactionVaultLinks.RelinkAsync(_context, tx.Id, cancellationToken);
        item.PurchaseTransactionId = tx.Id;
        _context.Transactions.Add(tx);

        var strategy = _context.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                await ReleaseFocusAsync(cancellationToken);
                var activeItems = await _context.WishlistItems
                    .Where(w => w.Id != item.Id && w.IsActive)
                    .OrderByDescending(w => w.CreatedAt)
                    .ToListAsync(cancellationToken);
                var focused = activeItems.FirstOrDefault(w => !w.IsPurchased)
                    ?? await _context.WishlistItems
                        .Where(w => w.Id != item.Id && !w.IsPurchased)
                        .OrderByDescending(w => w.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                foreach (var other in activeItems) other.IsActive = other.Id == focused?.Id;
                if (focused != null) focused.IsActive = true;

                await _context.SaveChangesAsync(cancellationToken);

                var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
                if (setting != null)
                {
                    var (cycleYear, cycleMonthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(TransactionDate.ToDateOnly(tx.Date), setting.CycleDay);
                    await _cycleBalanceService.InvalidateFromAsync(cycleYear, cycleMonthIndex);
                }

                await dbTransaction.CommitAsync(cancellationToken);
            });
        }
        catch (DbUpdateException) when (_context.Database.IsRelational())
        {
            // IsPurchased is a concurrency token and WishlistItemId has a filtered unique
            // index. The loser of a simultaneous purchase race returns the winner's
            // persisted result, making network retries idempotent.
            _context.ChangeTracker.Clear();
            var purchasedItem = await _context.WishlistItems
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
            var existingTransaction = await _context.Transactions
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.WishlistItemId == id, cancellationToken);
            if (purchasedItem?.IsPurchased == true && existingTransaction != null)
            {
                return new WishlistPurchaseResult(WishlistMutationStatus.Success, purchasedItem, existingTransaction);
            }

            throw;
        }

        return new WishlistPurchaseResult(WishlistMutationStatus.Success, item, tx);
    }

    public async Task<WishlistPurchaseResult> UnpurchaseWishlistItemAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var poolLock = await _sharedPoolMutationLock.AcquireAsync(cancellationToken);
        var item = await _context.WishlistItems.FindAsync([id], cancellationToken);
        if (item == null)
        {
            return new WishlistPurchaseResult(WishlistMutationStatus.NotFound);
        }

        var purchaseTransactionId = item.PurchaseTransactionId;
        var transaction = !string.IsNullOrWhiteSpace(purchaseTransactionId)
            ? await _context.Transactions.FindAsync([purchaseTransactionId], cancellationToken)
            : await _context.Transactions.FirstOrDefaultAsync(
                candidate => candidate.WishlistItemId == item.Id,
                cancellationToken);

        DateTime? affectedDate = transaction?.Date;

        item.IsPurchased = false;
        item.PurchasedAt = null;
        item.PurchaseTransactionId = null;

        var hasActiveUnpurchased = await _context.WishlistItems
            .AnyAsync(w => w.Id != item.Id && !w.IsPurchased && w.IsActive, cancellationToken);
        if (!hasActiveUnpurchased)
        {
            item.IsActive = true;
        }

        if (transaction != null)
        {
            var splits = await _context.Transactions
                .Where(t => t.Id.StartsWith(transaction.Id + "-split-"))
                .ToListAsync(cancellationToken);
            _context.Transactions.RemoveRange(splits);
            await TransactionVaultLinks.DetachAsync(_context, transaction.Id, cancellationToken);
            _context.Transactions.Remove(transaction);
        }

        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);

            if (affectedDate.HasValue)
            {
                var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
                if (setting != null)
                {
                    var (cycleYear, cycleMonthIndex) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(TransactionDate.ToDateOnly(affectedDate.Value), setting.CycleDay);
                    await _cycleBalanceService.InvalidateFromAsync(cycleYear, cycleMonthIndex);
                }
            }

            await dbTransaction.CommitAsync(cancellationToken);
        });

        return new WishlistPurchaseResult(WishlistMutationStatus.Success, item, transaction);
    }

    private static WishlistItemResult? ValidateItem(WishlistItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Name))
        {
            return new WishlistItemResult(WishlistMutationStatus.NameRequired, Message: "Item name is required.");
        }
        if (item.Name.Length > FinancialConstants.MaxNameLength)
        {
            return new WishlistItemResult(WishlistMutationStatus.NameRequired, Message: $"Use a name of up to {FinancialConstants.MaxNameLength} characters.");
        }
        if (item.Price > FinancialConstants.MaxMoneyAmount)
            return new WishlistItemResult(WishlistMutationStatus.PriceInvalid, Message: $"Item price cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.");
        if (item.Price <= 0)
        {
            return new WishlistItemResult(WishlistMutationStatus.PriceInvalid, Message: "Item price must be greater than zero.");
        }

        return null;
    }
}
