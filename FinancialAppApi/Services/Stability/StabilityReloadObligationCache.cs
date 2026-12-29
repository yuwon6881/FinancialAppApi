using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinancialAppApi.Services.Stability;

/// <summary>
/// Serializes what a cycle hands on to the next one for the <c>CycleBalance</c> cache: the open
/// obligations, and the balance corrections made while they were owed.
/// <para>
/// The cached aggregate (outstanding plus oldest date) cannot say which drawdown a carried
/// obligation came from, so a replay seeded from it alone falls back to one anonymous queue entry
/// and can no longer tell a partly-repaid drawdown from one already put back in full. Carrying the
/// identities is what lets every reported total count only what is still owed.
/// </para>
/// </summary>
public static class StabilityReloadObligationCache
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record CachedObligation(
        string TransactionId,
        decimal OriginalAmount,
        decimal RemainingAmount,
        string? Date,
        int? RepaymentCycles);

    private sealed record CachedCarry(List<CachedObligation>? Obligations, decimal Corrections);

    /// <summary>What a cached row says: null identities mean none are available.</summary>
    public sealed record Carry(IReadOnlyList<ReloadObligation>? Obligations, decimal Corrections);

    private static readonly Carry Nothing = new(null, 0m);

    /// <summary>Returns null when no withdrawal still owes money.</summary>
    public static string? Serialize(IReadOnlyList<ReloadObligation>? obligations, decimal corrections = 0m)
    {
        var open = (obligations ?? [])
            .Where(obligation => obligation.RemainingAmount > 0m)
            .Select(obligation => new CachedObligation(
                obligation.TransactionId,
                obligation.OriginalAmount,
                obligation.RemainingAmount,
                obligation.Date?.ToString("yyyy-MM-dd"),
                obligation.RepaymentCycles))
            .ToList();
        return open.Count == 0 ? null : JsonSerializer.Serialize(new CachedCarry(open, corrections), Options);
    }

    /// <summary>
    /// Has null obligations for absent or unreadable cached state, which the caller must treat as "no
    /// identities available" and fall back to the aggregate. Failing closed to null rather than to
    /// an empty list matters: an empty list would claim nothing is owed.
    /// </summary>
    public static Carry Deserialize(string? cached)
    {
        if (string.IsNullOrWhiteSpace(cached)) return Nothing;
        CachedCarry? carry;
        try
        {
            carry = JsonSerializer.Deserialize<CachedCarry>(cached, Options);
        }
        catch (JsonException)
        {
            return Nothing;
        }
        if (carry?.Obligations is not { Count: > 0 } parsed) return Nothing;

        if (parsed.Any(obligation => string.IsNullOrEmpty(obligation.TransactionId)
                || obligation.OriginalAmount < obligation.RemainingAmount
                || obligation.OriginalAmount <= 0m || obligation.RemainingAmount < 0m
)
            || parsed.Select(obligation => obligation.TransactionId)
                .Distinct(StringComparer.Ordinal).Count() != parsed.Count)
        {
            return Nothing;
        }

        // Older rows also carried withdrawals already settled; they have nothing left to repay.
        var open = parsed.Where(obligation => obligation.RemainingAmount > 0m)
            .Select(obligation => new ReloadObligation(
                obligation.TransactionId,
                obligation.OriginalAmount,
                obligation.RemainingAmount,
                DateOnly.TryParse(obligation.Date, out var date) ? date : null,
                obligation.RepaymentCycles))
            .ToList();
        return open.Count == 0 ? Nothing : new Carry(open, carry.Corrections);
    }

    /// <summary>
    /// Rebuilds the opening state for a cycle from the previous cycle's cached row. The aggregate
    /// stays authoritative for the amount owed; the identities only refine how it is attributed.
    /// </summary>
    public static ReloadState OpeningState(
        decimal outstanding,
        DateOnly? oldestDate,
        string? cachedObligations)
    {
        var (obligations, corrections) = Deserialize(cachedObligations);
        // The numeric column remains the authoritative cache contract. If an interrupted/manual
        // write left JSON that does not account for exactly that amount, discard the attribution
        // detail and replay the aggregate as one anonymous entry. Letting the detail win can create
        // or erase money at the cycle boundary.
        if (obligations is not null && obligations.Sum(item => item.RemainingAmount) != outstanding)
        {
            obligations = null;
            corrections = 0m;
        }
        return new ReloadState(outstanding, oldestDate, 0m, 0m, obligations, Corrections: corrections);
    }
}
