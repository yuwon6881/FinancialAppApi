using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace FinancialAppApi.Services.Documents;

public partial class DocumentVaultService
{
    // How far back a new upload may be filed. It is the same span records are worth keeping for, so
    // it reads from one place: a year that can still be filed is a year still worth keeping.
    private const int TaxYearLookbackYears = DocumentRetentionService.KeepYears;

    /// <summary>
    /// What a tax vault will accept: a photo of a receipt, or a PDF. `FileSignatureInspector` also
    /// recognises XML and JSON, and those are deliberately excluded here — a tax record is never one
    /// of them, and they are the only detected types a browser will both render and execute, which
    /// matters because <c>/documents/{id}/content</c> is served from the origin holding the auth
    /// cookie. Existing rows of those types stay listed and downloadable; only new uploads are refused.
    /// </summary>
    private static readonly HashSet<string> AcceptedUploadTypes = new(StringComparer.Ordinal)
    {
        "image/jpeg",
        "image/png",
        "image/webp",
        "image/heic",
        "image/heif",
        "application/pdf",
    };

    /// <summary>
    /// The same allowlist in the stable order the client advertises in its file picker. Precomputed
    /// because <see cref="GetConstraints"/> is called more than once per upload request.
    /// </summary>
    private static readonly string[] AcceptedUploadTypesInOrder = AcceptedUploadTypes.OrderBy(type => type, StringComparer.Ordinal).ToArray();

    private async Task<bool> IsReliefCategoryConfiguredAsync(
        int taxYear,
        string categoryId,
        CancellationToken ct)
    {
        var (rows, _) = await GetEffectiveCategoryRowsAsync(taxYear, ct);
        return rows.Any(row => row.CategoryId == categoryId);
    }

    /// <summary>
    /// The rules in force for a year, and the year they were written for: the year itself, the
    /// earlier one it inherits from, or null when nothing has been set up yet. The reliefs and the
    /// caps they share always come from the same year, and are copied to another one together.
    /// </summary>
    private sealed record EffectiveRules(List<TaxReliefCategoryLimit> Rows, List<TaxReliefSharedCap> Caps, int? SourceYear)
    {
        public static EffectiveRules None => new([], [], null);
    }

    private async Task<EffectiveRules> GetEffectiveRulesAsync(int taxYear, CancellationToken ct)
    {
        var (rows, sourceYear) = await GetEffectiveCategoryRowsAsync(taxYear, ct);
        var caps = sourceYear is { } year
            ? await _context.TaxReliefSharedCaps
                .AsNoTracking()
                .Where(cap => cap.TaxYear == year)
                .OrderBy(cap => cap.Id)
                .ToListAsync(ct)
            : [];
        return new EffectiveRules(rows, caps, sourceYear);
    }

    private async Task<(List<TaxReliefCategoryLimit> Rows, int? SourceYear)> GetEffectiveCategoryRowsAsync(
        int taxYear,
        CancellationToken ct)
    {
        var current = await _context.TaxReliefCategoryLimits
            .AsNoTracking()
            .Where(row => row.TaxYear == taxYear)
            .OrderBy(row => row.Id)
            .ToListAsync(ct);
        if (current.Count > 0)
        {
            return (current, taxYear);
        }

        var effectiveYear = await ConfiguredTaxYears()
            .Where(year => year <= taxYear)
            .OrderByDescending(year => year)
            .Select(year => (int?)year)
            .FirstOrDefaultAsync(ct);
        if (!effectiveYear.HasValue || effectiveYear == taxYear)
        {
            return ([], effectiveYear);
        }

        var inherited = await _context.TaxReliefCategoryLimits
            .AsNoTracking()
            .Where(row => row.TaxYear == effectiveYear.Value)
            .OrderBy(row => row.Id)
            .ToListAsync(ct);
        return (inherited, effectiveYear);
    }

    public async Task<Dictionary<int, TaxReliefCategoryDefinition[]>> GetCategoryBatchAsync(int[] years, CancellationToken ct)
    {
        var requested = years.Distinct().ToArray();
        var configured = await ConfiguredTaxYears().Where(y => y <= requested.Max()).ToListAsync(ct);
        var archived = requested.Where(y => !IsConfigurableTaxYear(y) && (y > MaxConfigurableTaxYear || !configured.Any(c => c <= y))).ToArray();
        var filed = archived.Length == 0 ? Array.Empty<int>() : await _context.VaultDocuments
            .Where(doc => archived.Contains(doc.TaxYear)).Select(doc => doc.TaxYear).Distinct().ToArrayAsync(ct);
        var sources = requested.Where(y => !archived.Contains(y) || filed.Contains(y))
            .ToDictionary(y => y, y => configured.Where(c => c <= y).DefaultIfEmpty().Max());
        var needed = sources.Values.Distinct().ToArray();
        var rows = await _context.TaxReliefCategoryLimits.AsNoTracking()
            .Where(row => needed.Contains(row.TaxYear)).OrderBy(row => row.Id).ToListAsync(ct);
        var byYear = rows.ToLookup(row => row.TaxYear);
        return sources.ToDictionary(pair => pair.Key, pair => byYear[pair.Value]
            .Select(row => ToDefinition(row, pair.Key == pair.Value ? null : pair.Value)).ToArray());
    }

    private IQueryable<int> ConfiguredTaxYears() => _context.TaxReliefCategoryLimits
        .Select(row => row.TaxYear)
        .Union(_context.TaxReliefEmptyYears.Select(row => row.TaxYear));

    /// <summary>
    /// The year's own rows, ready to edit: the ones it has, or copies of the ones it inherits. The
    /// copies are only staged. They are saved together with the edit that needed them, so an edit
    /// that is refused or fails leaves the year inheriting as it did before.
    /// </summary>
    private async Task<(List<TaxReliefCategoryLimit> Rows, List<TaxReliefSharedCap> Caps)> StageExplicitConfigurationAsync(
        int taxYear,
        EffectiveRules effective,
        CancellationToken ct) => effective.SourceYear == taxYear
            ? (await _context.TaxReliefCategoryLimits
                    .Where(row => row.TaxYear == taxYear)
                    .OrderBy(row => row.Id)
                    .ToListAsync(ct),
                await _context.TaxReliefSharedCaps
                    .Where(cap => cap.TaxYear == taxYear)
                    .OrderBy(cap => cap.Id)
                    .ToListAsync(ct))
            : CopyTaxYearRules(effective.Rows, effective.Caps, taxYear);

    private (List<TaxReliefCategoryLimit> Rows, List<TaxReliefSharedCap> Caps) CopyTaxYearRules(
        IEnumerable<TaxReliefCategoryLimit> categories,
        IEnumerable<TaxReliefSharedCap> caps,
        int taxYear)
    {
        var copies = categories.Select(row => new TaxReliefCategoryLimit
        {
            CategoryId = row.CategoryId,
            Name = row.Name,
            Limit = row.Limit,
            TaxYear = taxYear,
            SharedCapId = row.SharedCapId,
        }).ToList();
        var capCopies = caps.Select(cap => new TaxReliefSharedCap
        {
            CapId = cap.CapId,
            Name = cap.Name,
            Limit = cap.Limit,
            TaxYear = taxYear,
        }).ToList();
        _context.TaxReliefCategoryLimits.AddRange(copies);
        _context.TaxReliefSharedCaps.AddRange(capCopies);
        return (copies, capCopies);
    }

    private static TaxReliefCategoryDefinition ToDefinition(
        TaxReliefCategoryLimit row,
        int? inheritedFromYear = null) =>
        new(row.CategoryId, row.Name, row.Limit, inheritedFromYear.HasValue, inheritedFromYear);

    private static bool TryNormalizeCategoryInput(
        string? name,
        decimal limit,
        out string normalizedName)
    {
        normalizedName = name?.Trim() ?? string.Empty;
        return normalizedName.Length is > 0 and <= 120 &&
               // Kept to the cent, so less than half of one would be stored as no limit at all.
               MoneyRounding.RoundMoney(limit) is > 0 and <= FinancialConstants.MaxMoneyAmount;
    }

    private static string CreateCategoryId(
        string name,
        IReadOnlyCollection<TaxReliefCategoryLimit> existingRows)
    {
        var builder = new StringBuilder();
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var baseId = builder.ToString().Trim('-');
        if (baseId.Length == 0) baseId = "category";
        if (baseId.Length > 60) baseId = baseId[..60].TrimEnd('-');

        var candidate = baseId;
        var suffix = 2;
        while (existingRows.Any(row => string.Equals(row.CategoryId, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            var suffixText = $"-{suffix++}";
            candidate = baseId[..Math.Min(baseId.Length, 80 - suffixText.Length)] + suffixText;
        }

        return candidate;
    }

    private bool IsAllowedTaxYear(int taxYear)
    {
        var currentYear = _financialClock.Today.Year;
        return taxYear >= currentYear - TaxYearLookbackYears && taxYear <= currentYear;
    }

    /// <summary>
    /// The last year whose relief limits may be set up. Next year's budget is announced before the
    /// year begins, so its limits can be entered ahead; documents still cannot be filed under it.
    /// </summary>
    public int MaxConfigurableTaxYear => _financialClock.Today.Year + 1;

    private bool IsConfigurableTaxYear(int taxYear) => IsAllowedTaxYear(taxYear) || taxYear == MaxConfigurableTaxYear;

    private string GetTaxYearValidationMessage()
    {
        var currentYear = _financialClock.Today.Year;
        return $"Tax year must be between {currentYear - TaxYearLookbackYears} and {currentYear}.";
    }
}
