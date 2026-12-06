using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public sealed partial class CategorySuggestionService
{
    public async Task<CategoryCleanupApplyOutcome> ApplyCategoryCleanupAsync(IReadOnlyList<CategoryCleanupAction> actions)
    {
        if (actions.Count == 0)
        {
            return CategoryCleanupApplyOutcome.Ok(new CategoryCleanupApplyResult(0, []));
        }

        // Every action must run, and every undo it produces must fit back through this endpoint.
        // Refusing an oversized request is safer than applying a prefix of it or returning an undo
        // that would be trimmed on the way back (a merge produces three undo steps per category).
        if (actions.Count > MaxCleanupActions)
        {
            return CategoryCleanupApplyOutcome.Conflict($"Apply at most {MaxCleanupActions} category changes at a time.");
        }

        var appliedCount = 0;
        var undoActions = new List<CategoryCleanupAction>();
        string? conflictMessage = null;
        var strategy = _context.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            // CreateExecutionStrategy retries this whole delegate on a transient DB failure,
            // so state mutated by a previous (failed) attempt must be reset here -- otherwise
            // a retry after a partial run would double-count appliedCount/undoActions.
            appliedCount = 0;
            undoActions.Clear();
            conflictMessage = null;
            _context.ChangeTracker.Clear();

            await using var transaction = await _context.Database.BeginTransactionAsync();

            foreach (var action in actions)
            {
                var step = await _cleanupApplier.ApplySingleCleanupActionAsync(action, undoActions);
                if (step.ConflictMessage != null)
                {
                    conflictMessage = step.ConflictMessage;
                    await transaction.RollbackAsync();
                    return;
                }

                appliedCount += step.AppliedCount;
            }

            if (undoActions.Count > MaxCleanupActions)
            {
                conflictMessage = "This change is too large to undo in one step. Apply it to fewer categories at a time.";
                await transaction.RollbackAsync();
                return;
            }

            _context.SuppressCategoryLimitAlertCapture = true;
            try
            {
                await _context.SaveChangesAsync();
            }
            finally
            {
                _context.SuppressCategoryLimitAlertCapture = false;
            }
            await transaction.CommitAsync();
        });

        if (conflictMessage != null)
        {
            return CategoryCleanupApplyOutcome.Conflict(conflictMessage);
        }

        if (appliedCount > 0)
        {
            _categoryService.InvalidateCache();
        }

        return CategoryCleanupApplyOutcome.Ok(new CategoryCleanupApplyResult(appliedCount, undoActions));
    }
}
