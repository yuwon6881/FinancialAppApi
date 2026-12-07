using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Database;
using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Stability;

/// <summary>
/// The income plan in force from <see cref="EffectiveAt"/>. The other three shares and the redirect
/// are null when the revision predates their recording; callers then use the current settings.
/// </summary>
public sealed record StabilityPlanSnapshot(
    DateTime EffectiveAt,
    decimal TargetStabilityFund,
    decimal StabilityAlloc,
    decimal? EssentialsAlloc = null,
    decimal? GrowthAlloc = null,
    decimal? RewardsAlloc = null,
    string? StabilityOverflowRedirect = null);

/// <summary>One plan revision as the client receives it, so its split previews match the server's.</summary>
public sealed record StabilityPlanHistoryDto(
    string EffectiveAt,
    string Target,
    decimal? EssentialsAlloc,
    decimal? GrowthAlloc,
    decimal StabilityAlloc,
    decimal? RewardsAlloc,
    string? StabilityOverflowRedirect);

/// <summary>
/// Persists the income plan -- target, the four shares and the full-fund redirect -- as an
/// effective-dated timeline. A replay or a re-saved salary must use the plan that was in force when
/// the movement happened; applying today's settings to old rows can resurrect an obligation that
/// was already cleared, turn an ordinary salary into repayment, or re-split a salary differently.
/// </summary>
public sealed class StabilityPlanRevisionService
{
    internal static IEnumerable<ReloadPlanPoint> PointsForCycle(
        IReadOnlyList<StabilityPlanSnapshot> revisions, DateTime start, DateTime end, FinancialClock clock)
    {
        var startUtc = clock.UtcAtStartOfDay(DateOnly.FromDateTime(start));
        var endExclusiveUtc = clock.UtcAtStartOfDay(DateOnly.FromDateTime(end).AddDays(1));
        var opening = At(revisions, startUtc);
        return revisions
            .Where(revision => revision.EffectiveAt > startUtc && revision.EffectiveAt < endExclusiveUtc)
            .Select(revision => new ReloadPlanPoint(revision.EffectiveAt, revision.TargetStabilityFund))
            .Prepend(new ReloadPlanPoint(opening.EffectiveAt, opening.TargetStabilityFund));
    }
    private static readonly DateTime Baseline = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly AppDbContext _context;

    public StabilityPlanRevisionService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<StabilityPlanSnapshot>> GetAsync(
        FinancialSetting setting,
        CancellationToken cancellationToken = default)
    {
        var revisions = await _context.StabilityPlanRevisions
            .AsNoTracking()
            .OrderBy(revision => revision.EffectiveAt)
            .ThenBy(revision => revision.Id)
            .Select(revision => new StabilityPlanSnapshot(
                revision.EffectiveAt,
                revision.TargetStabilityFund,
                revision.StabilityAlloc,
                revision.EssentialsAlloc,
                revision.GrowthAlloc,
                revision.RewardsAlloc,
                revision.StabilityOverflowRedirect))
            .ToListAsync(cancellationToken);

        if (revisions.Count > 0) return revisions;

        // In-memory tests and a database created between the settings row and this migration can
        // legitimately have no history yet. The migration seeds existing users; this fallback
        // keeps first use deterministic until the baseline is written.
        return [Snapshot(Baseline, setting)];
    }

    public static IReadOnlyList<StabilityPlanHistoryDto> ToHistoryDto(IReadOnlyList<StabilityPlanSnapshot> revisions) =>
        revisions
            .Select(revision => new StabilityPlanHistoryDto(
                DateTime.SpecifyKind(revision.EffectiveAt, DateTimeKind.Utc)
                    .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                ObfuscationHelper.Obfuscate(revision.TargetStabilityFund),
                revision.EssentialsAlloc,
                revision.GrowthAlloc,
                revision.StabilityAlloc,
                revision.RewardsAlloc,
                revision.StabilityOverflowRedirect))
            .ToList();

    public async Task EnsureBaselineAsync(
        FinancialSetting setting,
        CancellationToken cancellationToken = default)
    {
        if (await _context.StabilityPlanRevisions.AnyAsync(cancellationToken)) return;

        _context.StabilityPlanRevisions.Add(Revision(Baseline, setting));
        await _context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>True when a settings change alters any part of the income plan.</summary>
    public static bool PlanChanged(FinancialSetting previous, FinancialSetting next) =>
        previous.TargetStabilityFund != next.TargetStabilityFund
        || previous.StabilityAlloc != next.StabilityAlloc
        || previous.EssentialsAlloc != next.EssentialsAlloc
        || previous.GrowthAlloc != next.GrowthAlloc
        || previous.RewardsAlloc != next.RewardsAlloc
        || !string.Equals(previous.StabilityOverflowRedirect, next.StabilityOverflowRedirect, StringComparison.Ordinal);

    /// <summary>
    /// When a change made at <paramref name="requested"/> takes effect: the moment the user made it
    /// (an offline change drains later than salaries queued behind it), but never before the newest
    /// recorded revision, which would rewrite history already acted on, nor after
    /// <paramref name="now"/>.
    /// <para>
    /// Nor before money already recorded. The queue drains in order, so a row on the server posted
    /// after the change was made came from another device or a direct action, under the old plan;
    /// the change takes effect just after it rather than reinterpreting it. The step is a whole
    /// millisecond so the client, whose clock has millisecond precision, orders it the same way.
    /// </para>
    /// </summary>
    public async Task<DateTime> ResolveEffectiveAtAsync(
        DateTime? requested,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        if (requested is not { } value) return nowUtc;
        var effective = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        if (effective >= nowUtc) return nowUtc;

        var newestRevision = await _context.StabilityPlanRevisions
            .OrderByDescending(revision => revision.EffectiveAt)
            .Select(revision => (DateTime?)revision.EffectiveAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (newestRevision is { } revisionFloor && effective < revisionFloor)
            effective = DateTime.SpecifyKind(revisionFloor, DateTimeKind.Utc);

        var newestRecorded = await _context.Transactions
            .Where(transaction => transaction.PostedAt >= effective && transaction.PostedAt <= nowUtc)
            .OrderByDescending(transaction => transaction.PostedAt)
            .Select(transaction => (DateTime?)transaction.PostedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (newestRecorded is { } recorded)
        {
            var utc = DateTime.SpecifyKind(recorded, DateTimeKind.Utc);
            var justAfter = utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMillisecond)).AddMilliseconds(1);
            effective = justAfter < nowUtc ? justAfter : nowUtc;
        }
        return effective;
    }

    public async Task AppendIfChangedAsync(
        FinancialSetting previous,
        FinancialSetting next,
        DateTime effectiveAt,
        CancellationToken cancellationToken = default)
    {
        if (!PlanChanged(previous, next)) return;

        if (!await _context.StabilityPlanRevisions.AnyAsync(cancellationToken))
        {
            _context.StabilityPlanRevisions.Add(Revision(Baseline, previous));
        }

        _context.StabilityPlanRevisions.Add(Revision(DateTime.SpecifyKind(effectiveAt, DateTimeKind.Utc), next));
    }

    public static StabilityPlanSnapshot At(
        IReadOnlyList<StabilityPlanSnapshot> revisions,
        DateTime timestamp)
    {
        if (revisions.Count == 0)
        {
            return new StabilityPlanSnapshot(Baseline, 0m, 0m);
        }

        var normalized = DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        StabilityPlanSnapshot? selected = null;
        foreach (var revision in revisions)
        {
            if (revision.EffectiveAt > normalized) break;
            selected = revision;
        }
        return selected ?? revisions[0];
    }

    /// <summary>A plan's four shares, with today's for any it did not record.</summary>
    public static IncomeSplitSpec SharesAt(FinancialSetting setting, StabilityPlanSnapshot? plan) =>
        IncomeSplitPlanner.SharesForPlan(
            plan?.EssentialsAlloc ?? setting.EssentialsAlloc,
            plan?.GrowthAlloc ?? setting.GrowthAlloc,
            plan?.RewardsAlloc ?? setting.RewardsAlloc,
            plan?.StabilityAlloc ?? setting.StabilityAlloc);

    /// <summary>
    /// A cycle's planned bucket targets: each income row at the shares of the plan it was posted
    /// under, so a later settings change does not rewrite what an earlier cycle was meant to set
    /// aside. The shares are the targets over the income; without income they are the plan in force
    /// at <paramref name="closingAt"/>.
    /// </summary>
    public static (IncomeSplitSpec Targets, IncomeSplitSpec Shares) PlannedTargets(
        FinancialSetting setting,
        IReadOnlyList<StabilityPlanSnapshot> revisions,
        IEnumerable<Transaction> income,
        DateTime closingAt)
    {
        decimal essentials = 0m, growth = 0m, stability = 0m, rewards = 0m, total = 0m;
        foreach (var row in income)
        {
            var shares = SharesAt(setting, At(revisions, row.PostedAt));
            essentials += row.Amount * shares.Essentials;
            growth += row.Amount * shares.Growth;
            stability += row.Amount * shares.Stability;
            rewards += row.Amount * shares.Rewards;
            total += row.Amount;
        }
        var targets = new IncomeSplitSpec(essentials, growth, stability, rewards);
        var planned = total > 0m
            ? new IncomeSplitSpec(essentials / total, growth / total, stability / total, rewards / total)
            : SharesAt(setting, At(revisions, closingAt));
        return (targets, planned);
    }

    /// <summary>A plan's full-fund redirect, or today's when it did not record one.</summary>
    public static string? RedirectAt(FinancialSetting setting, StabilityPlanSnapshot? plan) =>
        plan?.StabilityOverflowRedirect ?? setting.StabilityOverflowRedirect;

    private static StabilityPlanSnapshot Snapshot(DateTime effectiveAt, FinancialSetting setting) => new(
        effectiveAt,
        setting.TargetStabilityFund,
        setting.StabilityAlloc,
        setting.EssentialsAlloc,
        setting.GrowthAlloc,
        setting.RewardsAlloc,
        setting.StabilityOverflowRedirect);

    private static StabilityPlanRevision Revision(DateTime effectiveAt, FinancialSetting setting) => new()
    {
        EffectiveAt = effectiveAt,
        TargetStabilityFund = setting.TargetStabilityFund,
        StabilityAlloc = setting.StabilityAlloc,
        EssentialsAlloc = setting.EssentialsAlloc,
        GrowthAlloc = setting.GrowthAlloc,
        RewardsAlloc = setting.RewardsAlloc,
        StabilityOverflowRedirect = setting.StabilityOverflowRedirect,
    };
}
