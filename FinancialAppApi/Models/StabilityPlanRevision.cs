namespace FinancialAppApi.Models;

/// <summary>
/// The income plan that was in force at one point in time: the Stability target, all four shares
/// and the full-fund redirect. Reload replay and income splits use these revisions instead of
/// applying today's settings to old transactions.
/// </summary>
public sealed class StabilityPlanRevision : IUserOwnedEntity
{
    public long Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public DateTime EffectiveAt { get; set; }

    public decimal TargetStabilityFund { get; set; }

    public decimal StabilityAlloc { get; set; }

    // The three below and the redirect joined the revision on 2026-12-07; the migration stamped
    // existing rows with the settings of that day. A revision still without them (no settings row
    // at the time) is unknown, not zero, and readers fall back to the current settings.
    public decimal? EssentialsAlloc { get; set; }

    public decimal? GrowthAlloc { get; set; }

    public decimal? RewardsAlloc { get; set; }

    public string? StabilityOverflowRedirect { get; set; }
}
