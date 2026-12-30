using FinancialAppApi.Models;

namespace FinancialAppApi.Services.Documents;

/// <summary>
/// Limits that several reliefs count towards together. They belong to one tax year in the same way
/// the reliefs do: a year without rules of its own reads them from an earlier year, the first change
/// gives it its own copy of both, and changing a past year leaves every later year as it was.
/// </summary>
public partial class DocumentVaultService
{
    /// <summary>
    /// The id comes from the caller, so sending the same cap again after a lost reply finds the one
    /// already made instead of adding a second.
    /// </summary>
    public async Task<TaxReliefSharedCapMutationResult> AddSharedCapAsync(
        int taxYear,
        string? capId,
        string? name,
        decimal limit,
        IReadOnlyCollection<string>? categoryIds,
        CancellationToken ct = default)
    {
        if (!IsValidCapId(capId)) return Outcome(TaxReliefCategoryMutationStatus.Invalid);
        return await SaveSharedCapAsync(taxYear, capId!, name, limit, categoryIds, isNew: true, ct);
    }

    public async Task<TaxReliefSharedCapMutationResult> UpdateSharedCapAsync(
        int taxYear,
        string capId,
        string? name,
        decimal limit,
        IReadOnlyCollection<string>? categoryIds,
        CancellationToken ct = default,
        TaxReliefSharedCapSeen? seen = null)
    {
        if (!IsValidCapId(capId)) return Outcome(TaxReliefCategoryMutationStatus.Invalid);
        return await SaveSharedCapAsync(taxYear, capId, name, limit, categoryIds, isNew: false, ct, seen);
    }

    /// <summary>Removes the cap from one tax year. Its reliefs stay, each against its own limit again.</summary>
    public async Task<TaxReliefSharedCapMutationResult> DeleteSharedCapAsync(
        int taxYear,
        string capId,
        CancellationToken ct = default)
    {
        if (!IsValidCapId(capId) || !IsConfigurableTaxYear(taxYear)) return Outcome(TaxReliefCategoryMutationStatus.Invalid);

        await using var vaultLock = await AcquireVaultLockAsync(ct);
        var effective = await GetEffectiveRulesAsync(taxYear, ct);
        if (!effective.Caps.Any(cap => cap.CapId == capId)) return Outcome(TaxReliefCategoryMutationStatus.NotFound);

        await PreserveFollowingYearAsync(taxYear, effective, ct);
        var (rows, caps) = await StageExplicitConfigurationAsync(taxYear, effective, ct);
        foreach (var row in rows.Where(row => row.SharedCapId == capId)) row.SharedCapId = null;
        _context.TaxReliefSharedCaps.Remove(caps.First(cap => cap.CapId == capId));
        await _context.SaveChangesAsync(ct);
        return Outcome(TaxReliefCategoryMutationStatus.Saved);
    }

    private async Task<TaxReliefSharedCapMutationResult> SaveSharedCapAsync(
        int taxYear,
        string capId,
        string? name,
        decimal limit,
        IReadOnlyCollection<string>? categoryIds,
        bool isNew,
        CancellationToken ct,
        TaxReliefSharedCapSeen? seen = null)
    {
        if (!TryNormalizeCategoryInput(name, limit, out var normalizedName) ||
            categoryIds is null || categoryIds.Count == 0 || !IsConfigurableTaxYear(taxYear))
        {
            return Outcome(TaxReliefCategoryMutationStatus.Invalid);
        }

        await using var vaultLock = await AcquireVaultLockAsync(ct);
        var effective = await GetEffectiveRulesAsync(taxYear, ct);
        var existing = effective.Caps.FirstOrDefault(cap => cap.CapId == capId);
        if (isNew && existing is not null)
        {
            return Outcome(TaxReliefCategoryMutationStatus.Saved, ToDefinition(existing, effective.Rows));
        }
        if (!isNew && existing is null) return Outcome(TaxReliefCategoryMutationStatus.NotFound);
        var members = categoryIds.ToHashSet(StringComparer.Ordinal);
        // What the edit left as the device had it is no part of it, so another device's change stays.
        if (seen is not null && existing is not null)
        {
            if (normalizedName == seen.Name?.Trim()) normalizedName = existing.Name;
            if (limit == seen.Limit) limit = existing.Limit;
            if (seen.CategoryIds is not null && members.SetEquals(seen.CategoryIds))
                members = effective.Rows.Where(row => row.SharedCapId == capId).Select(row => row.CategoryId).ToHashSet(StringComparer.Ordinal);
        }
        if (effective.Caps.Any(cap => cap.CapId != capId &&
                                      string.Equals(cap.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            return Outcome(TaxReliefCategoryMutationStatus.Duplicate);
        }

        // A relief deleted on another device since the form was opened is left out. With none left
        // there is nothing for the cap to hold together.
        if (!effective.Rows.Any(row => members.Contains(row.CategoryId))) return Outcome(TaxReliefCategoryMutationStatus.Invalid);

        await PreserveFollowingYearAsync(taxYear, effective, ct);
        var (rows, caps) = await StageExplicitConfigurationAsync(taxYear, effective, ct);
        var saved = caps.FirstOrDefault(cap => cap.CapId == capId);
        if (saved is null)
        {
            saved = new TaxReliefSharedCap { CapId = capId, TaxYear = taxYear };
            _context.TaxReliefSharedCaps.Add(saved);
        }
        saved.Name = normalizedName;
        saved.Limit = limit;
        // One relief counts towards one cap at most, so joining this one leaves any other.
        foreach (var row in rows)
        {
            if (members.Contains(row.CategoryId)) row.SharedCapId = capId;
            else if (row.SharedCapId == capId) row.SharedCapId = null;
        }
        await _context.SaveChangesAsync(ct);
        return Outcome(TaxReliefCategoryMutationStatus.Saved, ToDefinition(saved, rows));
    }

    private static TaxReliefSharedCapMutationResult Outcome(
        TaxReliefCategoryMutationStatus status,
        TaxReliefSharedCapDefinition? cap = null) => new(status, cap);

    private static TaxReliefSharedCapDefinition ToDefinition(
        TaxReliefSharedCap cap,
        IEnumerable<TaxReliefCategoryLimit> rows) =>
        new(cap.CapId, cap.Name, cap.Limit, rows.Where(row => row.SharedCapId == cap.CapId).Select(row => row.CategoryId).ToList());

    private static bool IsValidCapId(string? capId) =>
        capId is { Length: > 0 and <= 80 } && capId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
