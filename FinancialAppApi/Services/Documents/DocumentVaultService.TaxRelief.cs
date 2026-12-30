using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Documents;

public partial class DocumentVaultService
{
    public async Task<TaxYearReliefSummary?> GetTaxYearSummaryAsync(int taxYear, CancellationToken ct = default) =>
        (await GetTaxYearOverviewAsync(taxYear, ct)).Summary;

    /// <summary>
    /// The year's totals together with its category rules. The overview shows both, and asking for
    /// them separately read the same rules from the database twice.
    /// </summary>
    public async Task<TaxYearReliefOverview> GetTaxYearOverviewAsync(int taxYear, CancellationToken ct = default)
    {
        var rules = await CanReadTaxYearAsync(taxYear, ct) ? await GetEffectiveRulesAsync(taxYear, ct) : EffectiveRules.None;
        var definitions = ToDefinitions(rules, taxYear);
        return new TaxYearReliefOverview(
            await SummarizeTaxYearAsync(taxYear, definitions, ct),
            definitions,
            rules.Caps.Select(cap => ToDefinition(cap, rules.Rows)).ToList());
    }

    private async Task<TaxYearReliefSummary?> SummarizeTaxYearAsync(
        int taxYear,
        IReadOnlyList<TaxReliefCategoryDefinition> definitions,
        CancellationToken ct)
    {
        // Aggregated per category in SQL rather than by pulling every document for the year back and
        // summing in memory. Only Confirmed MYR amounts count towards a relief limit, which is why
        // the currency and status appear inside each sum rather than as a filter over the whole set.
        var perCategory = await _context.VaultDocuments
            .AsNoTracking()
            .Where(document => document.TaxYear == taxYear)
            .GroupBy(document => document.ReliefCategory)
            .Select(group => new
            {
                ReliefCategory = group.Key,
                DocumentCount = group.Count(),
                Confirmed = group.Sum(document =>
                    document.AmountStatus == "Confirmed" && document.AmountCurrency == "MYR"
                        ? document.Amount ?? 0
                        : 0),
                Pending = group.Sum(document =>
                    document.AmountStatus == "NeedsReview" && document.AmountCurrency == "MYR"
                        ? document.Amount ?? 0
                        : 0),
                PendingReviewCount = group.Count(document =>
                    document.AmountStatus == "NeedsReview" && document.AmountCurrency == "MYR"),
                // Only a document with a figure in another currency. The reader marks a receipt OTHER
                // even when it finds no amount on it, and that one has nothing to leave out.
                OtherCurrencyDocumentCount = group.Count(document =>
                    document.AmountCurrency != "MYR" && document.Amount != null),
            })
            .ToListAsync(ct);

        if (perCategory.Count == 0 && definitions.Count == 0) return null;

        var totalsByCategory = perCategory
            .Where(entry => entry.ReliefCategory != null)
            .ToDictionary(entry => entry.ReliefCategory!, StringComparer.Ordinal);

        var summaries = definitions.Select(definition =>
        {
            totalsByCategory.TryGetValue(definition.Id, out var totals);
            return new TaxReliefCategorySummary(
                definition.Id,
                definition.Name,
                definition.Limit,
                totals?.Confirmed ?? 0,
                totals?.Pending ?? 0,
                totals?.DocumentCount ?? 0,
                totals?.PendingReviewCount ?? 0,
                totals?.OtherCurrencyDocumentCount ?? 0);
        }).ToList();

        return new TaxYearReliefSummary(
            taxYear,
            summaries.Sum(summary => summary.ConfirmedAmount),
            summaries.Sum(summary => summary.PendingReviewAmount),
            // Every document for the year, including any whose category is unset or no longer
            // configured — those are exactly the ones needing repair, so they must still be counted.
            perCategory.Sum(entry => entry.DocumentCount),
            summaries,
            // Those same documents on their own: they are in no category's row, so without this the
            // year's count is higher than its rows add up to and nothing says why.
            perCategory.Sum(entry => entry.DocumentCount) - summaries.Sum(summary => summary.DocumentCount));
    }

    public async Task<IReadOnlyList<TaxReliefCategoryDefinition>> GetReliefCategoriesAsync(
        int taxYear,
        CancellationToken ct = default)
    {
        if (!await CanReadTaxYearAsync(taxYear, ct)) return [];

        return ToDefinitions(await GetEffectiveRulesAsync(taxYear, ct), taxYear);
    }

    private static List<TaxReliefCategoryDefinition> ToDefinitions(EffectiveRules rules, int taxYear) =>
        rules.Rows.Select(row => ToDefinition(row, rules.SourceYear == taxYear ? null : rules.SourceYear)).ToList();

    public bool IsTaxYearAllowed(int taxYear) => IsAllowedTaxYear(taxYear);

    public int ResolveDefaultTaxYear(IReadOnlyList<int> availableYears) => _financialClock.Today.Year;

    // Freeze the next year's effective rules before changing history. Every later
    // inheriting year then keeps its previous values, even across gaps of many years.
    private async Task PreserveFollowingYearAsync(int year, EffectiveRules rules, CancellationToken ct)
    {
        if (year >= _financialClock.Today.Year || await ConfiguredTaxYears().ContainsAsync(year + 1, ct)) return;
        CopyTaxYearRules(rules.Rows, rules.Caps, year + 1);
        if (rules.Rows.Count == 0) _context.TaxReliefEmptyYears.Add(new TaxReliefEmptyYear
        {
            UserId = _context.RequireCurrentUserId(), TaxYear = year + 1,
        });
    }

    public async Task<bool> CanReadTaxYearAsync(int taxYear, CancellationToken ct = default) =>
        IsConfigurableTaxYear(taxYear)
        || (taxYear <= _financialClock.Today.Year && await ConfiguredTaxYears().AnyAsync(y => y <= taxYear, ct))
        || await _context.VaultDocuments.AsNoTracking().AnyAsync(document => document.TaxYear == taxYear, ct);

    /// <summary>The wording every caller uses when a tax year is out of range, so they cannot differ.</summary>
    public string TaxYearValidationMessage => GetTaxYearValidationMessage();

    public async Task<TaxReliefCategoryMutationResult> AddReliefCategoryAsync(
        int taxYear,
        string? name,
        decimal limit,
        string? sharedCapId = null,
        CancellationToken ct = default)
    {
        if (!TryNormalizeCategoryInput(name, limit, out var normalizedName))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Invalid);
        }
        if (!IsConfigurableTaxYear(taxYear))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Invalid);
        }

        await using var vaultLock = await AcquireVaultLockAsync(ct);
        var effective = await GetEffectiveRulesAsync(taxYear, ct);
        if (effective.Rows.FirstOrDefault(row => string.Equals(row.Name, normalizedName, StringComparison.OrdinalIgnoreCase)) is { } sameName)
        {
            // A device that lost the answer asks again. The relief is already there exactly as asked
            // for, and refusing it would also strand the documents the device files under it.
            return sameName.Name == normalizedName && sameName.Limit == MoneyRounding.RoundMoney(limit)
                ? new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Saved, ToDefinition(sameName))
                : new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Duplicate);
        }

        await PreserveFollowingYearAsync(taxYear, effective, ct);
        var (rows, caps) = await StageExplicitConfigurationAsync(taxYear, effective, ct);
        // The year is about to have a category again, so it is no longer deliberately empty.
        if (await _context.TaxReliefEmptyYears.FirstOrDefaultAsync(row => row.TaxYear == taxYear, ct) is { } emptyYear)
        {
            _context.TaxReliefEmptyYears.Remove(emptyYear);
        }
        var category = new TaxReliefCategoryLimit
        {
            CategoryId = CreateCategoryId(normalizedName, rows),
            Name = normalizedName,
            Limit = limit,
            TaxYear = taxYear,
            // Undoing a delete puts the relief back under the cap it counted towards. A cap that is
            // gone by then is simply not joined.
            SharedCapId = caps.FirstOrDefault(cap => cap.CapId == sharedCapId)?.CapId,
        };
        _context.TaxReliefCategoryLimits.Add(category);
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The lock above keeps two adds on this version apart, but an instance of the previous
            // version may still be running beside it, and then one of them loses on the unique index.
            // That is the same conflict the check reports, and it must read the same way rather than
            // escaping as a 500. Everything staged goes, not only the category: the copies of the
            // inherited rows failed with it.
            _context.ChangeTracker.Clear();
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Duplicate);
        }

        return new TaxReliefCategoryMutationResult(
            TaxReliefCategoryMutationStatus.Saved,
            ToDefinition(category));
    }

    public async Task<TaxReliefCategoryMutationResult> UpdateReliefCategoryAsync(
        int taxYear,
        string categoryId,
        string? name,
        decimal limit,
        CancellationToken ct = default,
        TaxReliefCategorySeen? seen = null)
    {
        if (!TryNormalizeCategoryInput(name, limit, out var normalizedName) ||
            string.IsNullOrWhiteSpace(categoryId) || categoryId.Length > 80 ||
            !IsConfigurableTaxYear(taxYear))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Invalid);
        }

        await using var vaultLock = await AcquireVaultLockAsync(ct);
        var effective = await GetEffectiveRulesAsync(taxYear, ct);
        if (effective.Rows.FirstOrDefault(row => row.CategoryId == categoryId) is not { } current)
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.NotFound);
        }
        // What the edit left as the device had it is no part of it, so a name or a limit changed on
        // another device meanwhile stays.
        if (seen is not null && normalizedName == seen.Name?.Trim()) normalizedName = current.Name;
        if (seen is not null && limit == seen.Limit) limit = current.Limit;
        if (effective.Rows.Any(row => row.CategoryId != categoryId &&
                                string.Equals(row.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Duplicate);
        }

        await PreserveFollowingYearAsync(taxYear, effective, ct);
        var (rows, _) = await StageExplicitConfigurationAsync(taxYear, effective, ct);
        var category = rows.First(row => row.CategoryId == categoryId);
        category.Name = normalizedName;
        category.Limit = limit;
        await _context.SaveChangesAsync(ct);

        return new TaxReliefCategoryMutationResult(
            TaxReliefCategoryMutationStatus.Saved,
            ToDefinition(category));
    }

    /// <summary>
    /// Removes a relief category from one tax year. Documents carry a required relief category,
    /// so the category cannot be removed while the change would take it away from one. For a past
    /// year that is only the year itself: the following year is given its own copy of the rules
    /// first, so nothing filed later loses anything.
    /// </summary>
    public async Task<TaxReliefCategoryMutationResult> DeleteReliefCategoryAsync(
        int taxYear,
        string categoryId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(categoryId) || categoryId.Length > 80 || !IsConfigurableTaxYear(taxYear))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Invalid);
        }

        await using var vaultLock = await AcquireVaultLockAsync(ct);
        var effective = await GetEffectiveRulesAsync(taxYear, ct);
        if (!effective.Rows.Any(row => row.CategoryId == categoryId))
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.NotFound);
        }

        var nextConfiguredYear = await ConfiguredTaxYears()
            .Where(year => year > taxYear)
            .OrderBy(year => year)
            .Select(year => (int?)year)
            .FirstOrDefaultAsync(ct);
        // The first year this change does not reach. See PreserveFollowingYearAsync.
        var unaffectedFrom = taxYear < _financialClock.Today.Year ? taxYear + 1 : nextConfiguredYear;
        var isInUse = await _context.VaultDocuments
            .AnyAsync(document => document.TaxYear >= taxYear &&
                (unaffectedFrom == null || document.TaxYear < unaffectedFrom) &&
                document.ReliefCategory == categoryId, ct);
        if (isInUse)
        {
            return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.InUse);
        }

        await PreserveFollowingYearAsync(taxYear, effective, ct);
        if (effective.SourceYear != taxYear)
        {
            CopyTaxYearRules(effective.Rows.Where(row => row.CategoryId != categoryId), effective.Caps, taxYear);
        }
        else
        {
            var category = await _context.TaxReliefCategoryLimits
                .SingleAsync(row => row.TaxYear == taxYear && row.CategoryId == categoryId, ct);
            _context.TaxReliefCategoryLimits.Remove(category);
        }
        if (effective.Rows.Count == 1 && !await _context.TaxReliefEmptyYears.AnyAsync(row => row.TaxYear == taxYear, ct))
        {
            _context.TaxReliefEmptyYears.Add(new TaxReliefEmptyYear
            {
                UserId = _context.RequireCurrentUserId(),
                TaxYear = taxYear,
            });
        }
        await _context.SaveChangesAsync(ct);

        return new TaxReliefCategoryMutationResult(TaxReliefCategoryMutationStatus.Saved);
    }

    public Task<bool> HasDocumentsForExportAsync(int? taxYear, CancellationToken ct = default)
    {
        return ExportQuery(taxYear, null).AnyAsync(ct);
    }

    public async Task WriteZipAsync(int? taxYear, Stream output, CancellationToken ct = default)
    {
        await WriteZipAsync(ExportQuery(taxYear, null), output, ct);
    }

    public async Task<bool> HasAllDocumentsForExportAsync(IReadOnlyCollection<int> ids, CancellationToken ct = default)
    {
        var distinctIds = ids.Distinct().ToArray();
        return distinctIds.Length > 0 && await ExportQuery(null, distinctIds).CountAsync(ct) == distinctIds.Length;
    }
}
