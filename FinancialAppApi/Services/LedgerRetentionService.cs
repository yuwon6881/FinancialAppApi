using FinancialAppApi.Database;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public sealed record LedgerRetentionResult(
    int PriceBars,
    int ReminderDeliveries,
    int AlertEvents,
    int AlertDeliveries,
    int AlertEvaluations,
    int OrphanedMilestones,
    int PushSubscriptions,
    int AiTurns = 0,
    int AiUsageDays = 0,
    int SearchCacheEntries = 0,
    int RefreshJobs = 0,
    int ExpiredAuthRecords = 0)
{
    public int Total => PriceBars
        + ReminderDeliveries
        + AlertEvents
        + AlertDeliveries
        + AlertEvaluations
        + OrphanedMilestones
        + PushSubscriptions
        + AiTurns
        + AiUsageDays
        + SearchCacheEntries
        + RefreshJobs
        + ExpiredAuthRecords;
}

/// <summary>
/// Prunes the append-only bookkeeping tables described by <see cref="LedgerRetentionPolicy"/>.
/// <para>
/// Every delete here is of derived or transient state -- market price history that can be refetched,
/// and notification receipts that only exist to make delivery idempotent. No financial record, and
/// nothing a report reads, is touched.
/// </para>
/// </summary>
public sealed class LedgerRetentionService
{
    private static readonly TimeSpan TerminalRefreshJobAge = TimeSpan.FromDays(1);

    private readonly AppDbContext _context;
    private readonly LedgerRetentionPolicy _policy;
    private readonly FinancialClock _clock;

    public LedgerRetentionService(
        AppDbContext context,
        LedgerRetentionPolicy policy,
        FinancialClock clock)
    {
        _context = context;
        _policy = policy;
        _clock = clock;
    }

    public async Task<LedgerRetentionResult> PruneAsync(CancellationToken cancellationToken = default)
    {
        if (!_policy.Enabled || !_context.Database.IsRelational())
        {
            return new LedgerRetentionResult(0, 0, 0, 0, 0, 0, 0);
        }

        var today = _clock.Today;
        var priceBarCutoff = today.AddDays(-_policy.PriceBarRetentionDays);
        var notificationCutoff = _clock.UtcNow.AddDays(-_policy.NotificationRetentionDays);
        var subscriptionCutoff = _clock.UtcNow.AddDays(-_policy.PushSubscriptionRetentionDays);

        // MarketPriceBars is a shared provider cache with no owner, so it carries no query filter.
        // Old history is compacted, not deleted: each series keeps its last bar of every month, which
        // is all a month-end valuation or a rebuild after a backdated edit needs, decades back.
        var priceBars = await _context.MarketPriceBars
            .Where(bar => bar.MarketDate < priceBarCutoff &&
                          _context.MarketPriceBars.Any(later =>
                              later.Provider == bar.Provider &&
                              later.ExternalInstrumentId == bar.ExternalInstrumentId &&
                              later.MarketDate > bar.MarketDate &&
                              later.MarketDate.Year == bar.MarketDate.Year &&
                              later.MarketDate.Month == bar.MarketDate.Month))
            .ExecuteDeleteAsync(cancellationToken);

        // The rest are user-owned. This runs outside any request, so the tenancy filter has no
        // current user to resolve and must be bypassed explicitly -- one of the narrow background
        // exceptions the fail-closed rule allows.
        var reminderDeliveries = await _context.PushReminderDeliveries
            .IgnoreQueryFilters()
            .Where(delivery => delivery.SentAt < notificationCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        var alertDeliveries = await _context.CategoryLimitAlertDeliveries
            .IgnoreQueryFilters()
            .Where(delivery => delivery.SentAt < notificationCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        var alertEvaluations = await _context.CategoryLimitAlertEvaluations
            .IgnoreQueryFilters()
            .Where(evaluation => evaluation.CreatedAt < notificationCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        // Only settled events. A still-open one is pending work no matter how old it looks.
        var alertEvents = await _context.CategoryLimitAlertEvents
            .IgnoreQueryFilters()
            .Where(alertEvent => alertEvent.CompletedAt != null && alertEvent.CreatedAt < notificationCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        // Milestones record "this threshold was already announced" and carry no timestamp of their
        // own, so they are pruned by the event they belong to rather than by age.
        var orphanedMilestones = await _context.CategoryLimitAlertMilestones
            .IgnoreQueryFilters()
            .Where(milestone => !_context.CategoryLimitAlertEvents
                .IgnoreQueryFilters()
                .Any(alertEvent => alertEvent.Id == milestone.EventId))
            .ExecuteDeleteAsync(cancellationToken);

        // Runs last, after the two delivery ledgers above have dropped their aged-out claims, so a
        // subscription freed by this same pass is collected now rather than a day later.
        //
        // Only rows that are already disabled: an enabled row is a live device no matter how long
        // ago it last changed, and a device that is simply never sent to would otherwise be
        // unsubscribed behind the user's back. Rows still named by a delivery claim are skipped
        // outright -- reusing the id while a claim survives is exactly the double-send the
        // soft-disable was protecting against, and the two retention horizons are configured
        // separately, so their relative order cannot be assumed.
        var pushSubscriptions = await _context.PushSubscriptions
            .IgnoreQueryFilters()
            .Where(subscription =>
                !subscription.Enabled
                && subscription.UpdatedAt < subscriptionCutoff
                && !_context.PushReminderDeliveries
                    .IgnoreQueryFilters()
                    .Any(delivery => delivery.SubscriptionId == subscription.Id)
                && !_context.CategoryLimitAlertDeliveries
                    .IgnoreQueryFilters()
                    .Any(delivery => delivery.SubscriptionId == subscription.Id))
            .ExecuteDeleteAsync(cancellationToken);

        // Ask AI turns past the retention horizon, plus any turn still Pending long after a real
        // turn could run -- one a crash left behind. A live Pending turn is never that old.
        var turnCutoff = _clock.UtcNow.AddDays(-_policy.AiTurnRetentionDays);
        var abandonedCutoff = _clock.UtcNow - AiConversationMemoryService.AbandonedPendingTurnAge;
        var aiTurns = await _context.AiConversationTurns
            .IgnoreQueryFilters()
            .Where(turn => turn.CreatedAt < turnCutoff || (turn.Status != "Completed" && turn.CreatedAt < abandonedCutoff))
            .ExecuteDeleteAsync(cancellationToken);

        var usageCutoff = DateOnly.FromDateTime(_clock.UtcNow).AddDays(-_policy.AiUsageRetentionDays);
        var aiUsageDays = await _context.AiUsageDays
            .IgnoreQueryFilters()
            .Where(day => day.Date < usageCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        // Search results are only served while unexpired, and an expired row is otherwise only
        // replaced if someone repeats that exact query -- so every distinct query left one behind.
        var now = _clock.UtcNow;
        var searchCacheEntries = await _context.InstrumentSearchCaches
            .Where(entry => entry.ExpiresAt < now)
            .ExecuteDeleteAsync(cancellationToken);

        // Only finished jobs: a refresh resumes its Pending/Running row, and nothing reads a job
        // once it has completed or been superseded.
        var jobCutoff = now - TerminalRefreshJobAge;
        var refreshJobs = await _context.MarketDataRefreshJobs
            .IgnoreQueryFilters()
            .Where(job => job.CompletedAt != null && job.CompletedAt < jobCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        // Expired auth rows are already rejected on use and deleted when their owner next signs in;
        // this collects the ones whose owner never comes back.
        var expiredAuthRecords = await _context.UserSessions
            .IgnoreQueryFilters()
            .Where(session => session.ExpiresAt < now)
            .ExecuteDeleteAsync(cancellationToken);
        expiredAuthRecords += await _context.WebAuthnChallenges
            .IgnoreQueryFilters()
            .Where(challenge => challenge.ExpiresAt < now)
            .ExecuteDeleteAsync(cancellationToken);
        expiredAuthRecords += await _context.PendingTwoFactors
            .IgnoreQueryFilters()
            .Where(pending => pending.ExpiresAt < now)
            .ExecuteDeleteAsync(cancellationToken);
        expiredAuthRecords += await _context.PersonalApiTokens
            .IgnoreQueryFilters()
            .Where(token => token.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        return new LedgerRetentionResult(
            priceBars,
            reminderDeliveries,
            alertEvents,
            alertDeliveries,
            alertEvaluations,
            orphanedMilestones,
            pushSubscriptions,
            aiTurns,
            aiUsageDays,
            searchCacheEntries,
            refreshJobs,
            expiredAuthRecords);
    }
}
