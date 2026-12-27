using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>
/// Applies individual category-cleanup actions (add/delete/merge and their undo
/// counterparts) inside the transaction that <see cref="CategorySuggestionService.ApplyCategoryCleanupAsync"/>
/// manages. Pure mechanism: mutates the change tracker and records undo actions;
/// the caller owns the transaction, save, and cache invalidation.
/// </summary>
public sealed class CategoryCleanupApplier
{
    internal sealed record CleanupStepResult(int AppliedCount, string? ConflictMessage)
    {
        public static CleanupStepResult Applied(int count) => new(count, null);
        public static CleanupStepResult Conflict(string message) => new(0, message);
    }

    // How many moved rows one undo action may carry. A merge that would exceed it is refused
    // rather than applied with an undo that could only restore part of it.
    internal const int MaxUndoIds = 5000;

    // How many categories one action may name. Larger requests are refused, never trimmed, so a
    // merge or delete cannot silently skip a category the user selected.
    internal const int MaxCategoriesPerAction = 20;

    private readonly AppDbContext _context;
    private readonly FinancialClock _clock;

    public CategoryCleanupApplier(AppDbContext context, FinancialClock? clock = null)
    {
        _context = context;
        _clock = clock ?? FinancialClock.Utc;
    }

    internal async Task<CleanupStepResult> ApplySingleCleanupActionAsync(CategoryCleanupAction action, List<CategoryCleanupAction> undoActions)
    {
        return action.Type.Trim().ToLowerInvariant() switch
        {
            "add" => CleanupStepResult.Applied(await ApplyAddCategoryAsync(action, undoActions)),
            "delete" => await ApplyDeleteCategoryAsync(action, undoActions),
            "merge" => await ApplyMergeCategoryAsync(action, undoActions),
            "deletebyname" => await ApplyDeleteByNameAsync(action),
            "restoretransactions" => CleanupStepResult.Applied(await ApplyRestoreTransactionsAsync(action)),
            "restorerecurringpayments" => CleanupStepResult.Applied(await ApplyRestoreRecurringPaymentsAsync(action)),
            "restoreguides" => CleanupStepResult.Applied(await ApplyRestoreGuidesAsync(action)),
            _ => CleanupStepResult.Applied(0)
        };
    }

    private async Task<int> ApplyAddCategoryAsync(CategoryCleanupAction action, List<CategoryCleanupAction> undoActions)
    {
        var name = CategorySuggestionService.CleanCategoryName(action.NewCategoryName);
        if (name == null || TransactionCategoryService.IsReservedName(name))
        {
            return 0;
        }

        var exists = await _context.TransactionCategories.AnyAsync(c => c.Name.ToLower() == name.ToLower());
        if (exists)
        {
            return 0;
        }

        var type = CategoryFlowType.Normalize(action.CategoryType);
        if (action.CycleLimit is <= 0m or > 9_999_999_999.99m
            || action.CycleLimit.HasValue && !CategoryFlowType.AllowsSpendingGuide(type))
            return 0;
        var categoryId = string.IsNullOrWhiteSpace(action.CategoryId) ? $"cat-{Guid.NewGuid():N}" : action.CategoryId.Trim();
        _context.TransactionCategories.Add(new TransactionCategory
        {
            Id = categoryId, Name = name, Type = type, CycleLimit = action.CycleLimit,
        });
        if (action.CycleLimit.HasValue) await CategorySpendingGuideWriter.UpsertAsync(_context, _clock, name, action.CycleLimit);
        undoActions.Insert(0, new CategoryCleanupAction("deleteByName", Categories: [name]));
        return 1;
    }

    private async Task<CleanupStepResult> ApplyDeleteCategoryAsync(CategoryCleanupAction action, List<CategoryCleanupAction> undoActions)
    {
        if (CountActionCategories(action.Categories) > MaxCategoriesPerAction)
        {
            return CleanupStepResult.Conflict($"Remove at most {MaxCategoriesPerAction} categories at a time.");
        }

        var applied = 0;
        foreach (var name in NormalizeActionCategories(action.Categories))
        {
            var category = await _context.TransactionCategories.FirstOrDefaultAsync(c => c.Name.ToLower() == name.ToLower());
            if (category == null || TransactionCategoryService.IsReservedName(category.Name))
            {
                continue;
            }

            var inUse = await IsInUseAsync(category.Name);
            if (inUse)
            {
                return CleanupStepResult.Conflict("Category is in use. Choose a replacement category before deleting it.");
            }

            await RemoveCategoryAsync(category);
            undoActions.Insert(0, RestoreCategory(category));
            applied++;
        }

        return CleanupStepResult.Applied(applied);
    }

    private async Task<CleanupStepResult> ApplyMergeCategoryAsync(CategoryCleanupAction action, List<CategoryCleanupAction> undoActions)
    {
        var targetName = CategorySuggestionService.CleanCategoryName(action.TargetCategory);
        if (targetName == null || TransactionCategoryService.IsReservedName(targetName))
        {
            return CleanupStepResult.Applied(0);
        }

        var target = await _context.TransactionCategories.FirstOrDefaultAsync(c => c.Name.ToLower() == targetName.ToLower());
        if (target == null)
        {
            return CleanupStepResult.Conflict("Replacement category no longer exists.");
        }

        if (CountActionCategories(action.Categories) > MaxCategoriesPerAction)
        {
            return CleanupStepResult.Conflict($"Merge at most {MaxCategoriesPerAction} categories at a time.");
        }

        var targetFlow = CategoryFlowType.Normalize(target.Type);
        var applied = 0;
        foreach (var sourceName in NormalizeActionCategories(action.Categories))
        {
            if (string.Equals(sourceName, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var source = await _context.TransactionCategories.FirstOrDefaultAsync(c => c.Name.ToLower() == sourceName.ToLower());
            if (source == null || TransactionCategoryService.IsReservedName(source.Name))
            {
                continue;
            }

            var transactions = await _context.Transactions
                .Where(t => t.Category.ToLower() == source.Name.ToLower())
                .ToListAsync();
            var recurringPayments = await _context.RecurringPayments
                .Where(rp => rp.Category.ToLower() == source.Name.ToLower())
                .ToListAsync();

            // Undo replays the exact rows that moved, so a merge larger than one undo payload
            // can carry would leave the rest silently stuck under the destination category.
            if (transactions.Count > MaxUndoIds || recurringPayments.Count > MaxUndoIds)
            {
                return CleanupStepResult.Conflict(
                    $"{source.Name} has too many entries to merge in one step. Move them in smaller batches so the merge stays undoable.");
            }

            // The destination's saved flow decides which side of the ledger its entries read on.
            // Moving money in under a money-out category (or the reverse) would misfile them, so
            // the merge is refused with the counts that conflict.
            var flowConflict = FlowConflict(targetFlow, transactions, recurringPayments.Count);
            if (flowConflict != null)
            {
                return CleanupStepResult.Conflict(
                    $"{target.Name} only accepts {FlowLabel(targetFlow)}, but {source.Name} has {flowConflict}. Choose a destination that accepts both, or change its flow first.");
            }

            var transactionIds = transactions.Select(t => t.Id).ToList();
            var recurringPaymentIds = recurringPayments.Select(rp => rp.Id).ToList();

            foreach (var transaction in transactions)
            {
                transaction.Category = target.Name;
            }

            foreach (var recurringPayment in recurringPayments)
            {
                recurringPayment.Category = target.Name;
            }

            var (guideCycleKey, guidesBefore) = await CategorySpendingGuideWriter.FoldPastIntoAsync(_context, _clock, source.Name, target.Name);
            if (guidesBefore.Count > 0)
            {
                undoActions.Insert(0, new CategoryCleanupAction("restoreGuides", Categories: [source.Name, target.Name], CycleKey: guideCycleKey, Guides: guidesBefore));
            }

            await RemoveCategoryAsync(source);
            // Categories carries the destination the rows moved into. Undo restores only rows that
            // are still there, so a correction made after the merge is never overwritten.
            undoActions.Insert(0, new CategoryCleanupAction("restoreRecurringPayments", Categories: [target.Name], TargetCategory: source.Name, RecurringPaymentIds: recurringPaymentIds));
            undoActions.Insert(0, new CategoryCleanupAction("restoreTransactions", Categories: [target.Name], TargetCategory: source.Name, TransactionIds: transactionIds));
            undoActions.Insert(0, RestoreCategory(source));
            applied++;
        }

        return CleanupStepResult.Applied(applied);
    }

    private async Task<CleanupStepResult> ApplyDeleteByNameAsync(CategoryCleanupAction action)
    {
        var applied = 0;
        foreach (var name in NormalizeActionCategories(action.Categories))
        {
            var category = await _context.TransactionCategories.FirstOrDefaultAsync(c => c.Name.ToLower() == name.ToLower());
            if (category == null || TransactionCategoryService.IsReservedName(category.Name))
            {
                continue;
            }

            var inUse = await IsInUseAsync(category.Name);
            if (inUse)
            {
                return CleanupStepResult.Conflict("Undo could not remove a category that is now in use.");
            }

            await RemoveCategoryAsync(category);
            applied++;
        }

        return CleanupStepResult.Applied(applied);
    }

    private async Task RemoveCategoryAsync(TransactionCategory category)
    {
        if (category.CycleLimit.HasValue
            || await _context.CategorySpendingGuides.AnyAsync(guide => guide.CategoryName == category.Name))
            await CategorySpendingGuideWriter.UpsertAsync(_context, _clock, category.Name, null);

        _context.TransactionCategories.Remove(category);
    }

    private static CategoryCleanupAction RestoreCategory(TransactionCategory category) =>
        new("add", NewCategoryName: category.Name, CategoryId: category.Id, CategoryType: category.Type, CycleLimit: category.CycleLimit);

    private async Task<int> ApplyRestoreTransactionsAsync(CategoryCleanupAction action)
    {
        var target = CategorySuggestionService.CleanCategoryName(action.TargetCategory);
        var ids = NormalizeIds(action.TransactionIds);
        if (target == null || ids.Count == 0)
        {
            return 0;
        }

        var movedInto = MovedInto(action);
        var transactions = await _context.Transactions.Where(t => ids.Contains(t.Id)).ToListAsync();
        var restorable = transactions
            .Where(t => movedInto == null || string.Equals(t.Category, movedInto, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var transaction in restorable)
        {
            transaction.Category = target;
        }

        return restorable.Count;
    }

    private async Task<int> ApplyRestoreRecurringPaymentsAsync(CategoryCleanupAction action)
    {
        var target = CategorySuggestionService.CleanCategoryName(action.TargetCategory);
        var ids = NormalizeIds(action.RecurringPaymentIds);
        if (target == null || ids.Count == 0)
        {
            return 0;
        }

        var movedInto = MovedInto(action);
        var recurringPayments = await _context.RecurringPayments.Where(rp => ids.Contains(rp.Id)).ToListAsync();
        var restorable = recurringPayments
            .Where(rp => movedInto == null || string.Equals(rp.Category, movedInto, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var recurringPayment in restorable)
        {
            recurringPayment.Category = target;
        }

        return restorable.Count;
    }

    private async Task<int> ApplyRestoreGuidesAsync(CategoryCleanupAction action)
    {
        var names = NormalizeActionCategories(action.Categories);
        if (names.Count == 0 || string.IsNullOrWhiteSpace(action.CycleKey) || action.Guides == null) return 0;
        // The payload comes back from the client, so it may only describe the named categories with valid amounts.
        if (action.Guides.Any(guide => !names.Contains(guide.CategoryName, StringComparer.OrdinalIgnoreCase)
            || guide.EffectiveFromCycleKey.Length != 7 || string.CompareOrdinal(guide.EffectiveFromCycleKey, action.CycleKey) >= 0
            || guide.LimitAmount is <= 0m or > 9_999_999_999.99m)) return 0;
        await CategorySpendingGuideWriter.RestorePastAsync(_context, names, action.CycleKey, action.Guides);
        return 1;
    }

    // Undo payloads written before the guard existed carry no destination; they restore as before.
    private static string? MovedInto(CategoryCleanupAction action) =>
        action.Categories is { Count: > 0 } names ? CategorySuggestionService.CleanCategoryName(names[0]) : null;

    internal static string? FlowConflict(string targetFlow, IReadOnlyCollection<Transaction> transactions, int recurringPaymentCount)
    {
        if (targetFlow == CategoryFlowType.Both) return null;
        // Recurring payments are bills, so they always read as money out.
        var wrongSide = targetFlow == CategoryFlowType.Inflow
            ? transactions.Count(t => t.Amount < 0) + recurringPaymentCount
            : transactions.Count(t => t.Amount > 0);
        if (wrongSide == 0) return null;
        var noun = targetFlow == CategoryFlowType.Inflow ? "money-out entr" : "money-in entr";
        return $"{wrongSide} {noun}{(wrongSide == 1 ? "y" : "ies")}";
    }

    internal static string FlowLabel(string flow) => flow == CategoryFlowType.Inflow ? "money in" : "money out";

    // Skipped bills leave zero rows that no list shows; they do not keep a category.
    private async Task<bool> IsInUseAsync(string name) =>
        await _context.Transactions.AnyAsync(t => t.Category.ToLower() == name.ToLower() && t.LedgerCategory.ToLower() != "discarded") ||
        await _context.RecurringPayments.AnyAsync(rp => rp.Category.ToLower() == name.ToLower());

    private static int CountActionCategories(IEnumerable<string>? categories) =>
        (categories ?? [])
            .Select(CategorySuggestionService.CleanCategoryName)
            .Where(name => name != null && !TransactionCategoryService.IsReservedName(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

    private static IReadOnlyList<string> NormalizeActionCategories(IEnumerable<string>? categories)
    {
        return (categories ?? [])
            .Select(CategorySuggestionService.CleanCategoryName)
            .Where(name => name != null && !TransactionCategoryService.IsReservedName(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> NormalizeIds(IEnumerable<string>? ids)
    {
        return (ids ?? [])
            .Select(id => id.Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxUndoIds)
            .ToList();
    }
}
