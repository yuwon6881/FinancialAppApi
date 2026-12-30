using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinancialAppApi.Services.Documents;

/// <summary>
/// A read-only projection of a vault document for API responses.
/// </summary>
public sealed record VaultDocumentDto(
    int Id,
    string OriginalFileName,
    string ContentType,
    long SizeBytes,
    int TaxYear,
    string? ReliefCategory,
    decimal? Amount,
    string AmountCurrency,
    string AmountStatus,
    decimal? AmountConfidence,
    string? AmountExtractionMessage,
    string? TransactionId,
    DateTime UploadedAt,
    DateOnly RetentionUntil);

/// <summary>
/// Per-user storage usage summary for the document vault. <paramref name="QuotaBytes"/> is echoed
/// from configuration so the client's usage meter reports the real limit rather than assuming one.
/// </summary>
public sealed record DocumentVaultUsage(long TotalBytes, int DocumentCount, long QuotaBytes);
public sealed record DocumentVaultConstraints(
    long MaxDocumentBytes,
    int MaxBulkDocuments,
    long MaxTotalBytesPerUser,
    IReadOnlyList<string> AcceptedUploadTypes);
public sealed record TaxReliefCategoryDefinition(
    string Id,
    string Name,
    decimal Limit,
    bool IsInherited = false,
    int? InheritedFromYear = null);
public sealed record TaxReliefCategorySummary(
    string Id,
    string Name,
    decimal Limit,
    decimal ConfirmedAmount,
    decimal PendingReviewAmount,
    int DocumentCount,
    int PendingReviewCount,
    int OtherCurrencyDocumentCount);
public sealed record TaxYearReliefSummary(
    int TaxYear,
    decimal ConfirmedAmount,
    decimal PendingReviewAmount,
    int DocumentCount,
    IReadOnlyList<TaxReliefCategorySummary> Categories,
    int UnassignedDocumentCount = 0);
/// <summary>One limit that the named reliefs count towards together, on top of the limit each has itself.</summary>
public sealed record TaxReliefSharedCapDefinition(
    string Id,
    string Name,
    decimal Limit,
    IReadOnlyList<string> CategoryIds);
/// <summary>One tax year's totals with the category rules they were measured against.</summary>
public sealed record TaxYearReliefOverview(
    TaxYearReliefSummary? Summary,
    IReadOnlyList<TaxReliefCategoryDefinition> ReliefCategories,
    IReadOnlyList<TaxReliefSharedCapDefinition> SharedCaps);

/// <summary>What a delete attempt actually did. Only <see cref="StorageFailed"/> is a failure.</summary>
public enum DocumentDeleteOutcome
{
    Deleted,
    AlreadyGone,
    StorageFailed
}

public enum TaxReliefCategoryMutationStatus
{
    Saved,
    Invalid,
    Duplicate,
    NotFound,
    InUse
}

/// <summary>A relief as a device had it when it was edited there.</summary>
public sealed record TaxReliefCategorySeen(string? Name, decimal? Limit);

/// <summary>A shared cap as a device had it when it was edited there.</summary>
public sealed record TaxReliefSharedCapSeen(string? Name, decimal? Limit, IReadOnlyList<string>? CategoryIds);

public sealed record TaxReliefCategoryMutationResult(
    TaxReliefCategoryMutationStatus Status,
    TaxReliefCategoryDefinition? Category = null);

public sealed record TaxReliefSharedCapMutationResult(
    TaxReliefCategoryMutationStatus Status,
    TaxReliefSharedCapDefinition? Cap = null);

/// <summary>
/// Outcome codes for a vault document upload attempt.
/// </summary>
public enum DocumentVaultCreateStatus
{
    Created,
    InvalidMetadata,
    FileTooLarge,
    QuotaExceeded,
    UnsupportedType,
    StorageUnavailable
}

/// <summary>
/// The result of a vault document upload attempt.
/// </summary>
public sealed record DocumentVaultCreateResult(
    DocumentVaultCreateStatus Status,
    int? DocumentId = null,
    string? Message = null);

/// <summary>
/// Manages the lifecycle of user-uploaded vault documents: upload, download, deletion, listing and
/// tax-relief category configuration. The two metadata write paths live in
/// <c>DocumentVaultService.Update.cs</c>; how long records are kept lives in
/// <see cref="DocumentRetentionService"/>.
/// </summary>
public sealed partial class DocumentVaultService
{
    private readonly AppDbContext _context;
    private readonly IDocumentVaultStore _store;
    private readonly IOptionsMonitor<DocumentVaultOptions> _options;
    private readonly ILogger<DocumentVaultService> _logger;
    private readonly FinancialClock _financialClock;
    private readonly VaultAmountExtractor? _amountExtractor;

    public DocumentVaultService(
        AppDbContext context,
        IDocumentVaultStore store,
        IOptionsMonitor<DocumentVaultOptions> options,
        ILogger<DocumentVaultService> logger,
        FinancialClock? financialClock = null,
        VaultAmountExtractor? amountExtractor = null)
    {
        _context = context;
        _store = store;
        _options = options;
        _logger = logger;
        _financialClock = financialClock ?? FinancialClock.Utc;
        _amountExtractor = amountExtractor;
    }

    public async Task<DocumentVaultCreateResult> CreateAsync(
        string originalFileName,
        byte[] fileData,
        int taxYear,
        string? transactionId,
        string? clientKey,
        string? reliefCategory = null,
        CancellationToken ct = default,
        decimal? amountOverride = null,
        string? amountCurrencyOverride = null)
    {
        var options = _options.CurrentValue;
        reliefCategory = string.IsNullOrWhiteSpace(reliefCategory) ? null : reliefCategory.Trim();
        var normalizedAmountCurrency = string.IsNullOrWhiteSpace(amountCurrencyOverride)
            ? null
            : amountCurrencyOverride.Trim().ToUpperInvariant();

        if (!_store.IsConfigured)
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.StorageUnavailable, Message: "Document storage is not configured.");
        }

        if (reliefCategory == null)
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.InvalidMetadata, Message: "A tax relief category is required.");
        }

        if (!IsAllowedTaxYear(taxYear))
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.InvalidMetadata, Message: GetTaxYearValidationMessage());
        }

        if (string.IsNullOrWhiteSpace(originalFileName) || originalFileName.Length > 255 ||
            transactionId?.Length > 450 ||
            clientKey?.Length > 64 ||
            reliefCategory.Length > 80 ||
            amountOverride is < 0 or > FinancialConstants.MaxMoneyAmount ||
            // No currency means ringgit, the app's own. Files staged on a device by an older version
            // carry an amount and nothing else, and refusing them lost the attachment.
            (amountOverride.HasValue && normalizedAmountCurrency is not (null or "MYR" or "OTHER")) ||
            !await IsReliefCategoryConfiguredAsync(taxYear, reliefCategory, ct))
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.InvalidMetadata, Message: "Document metadata is invalid.");
        }

        if (fileData.LongLength > options.MaxDocumentBytes)
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.FileTooLarge, Message: "The document exceeds the maximum allowed size.");
        }

        var userId = _context.RequireCurrentUserId();
        clientKey = string.IsNullOrWhiteSpace(clientKey) ? null : clientKey;
        if (await FindIdByClientKeyAsync(clientKey, ct) is { } existingId)
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.Created, existingId);
        }

        if (await ExceedsQuotaAsync(fileData.LongLength, ct))
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.QuotaExceeded, Message: "Storage quota exceeded.");
        }

        var mimeType = FileSignatureInspector.DetectMimeType(fileData);
        if (mimeType == null || !AcceptedUploadTypes.Contains(mimeType))
        {
            return new DocumentVaultCreateResult(
                DocumentVaultCreateStatus.UnsupportedType,
                Message: "Upload a photo or a PDF. Other kinds of file cannot be kept as tax evidence.");
        }

        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fileData))
            .ToLowerInvariant();

        var extraction = amountOverride.HasValue
            ? new VaultAmountExtraction(amountOverride.Value, normalizedAmountCurrency ?? "MYR", null, "Confirmed", null)
            : _amountExtractor == null
                ? new VaultAmountExtraction(null, "MYR", null, "Unavailable", "AI amount extraction is unavailable.")
                : await _amountExtractor.ExtractAsync(originalFileName, mimeType, fileData, ct);

        // INVARIANT: StorageObjectPath is an immutable opaque key. The tax year appears in it only
        // because it was convenient when the object was written, and re-filing a document to another
        // year deliberately does not move the object — so the prefix and VaultDocument.TaxYear
        // legitimately disagree from then on. Never parse a tax year out of this path, and never key
        // a storage-side lifecycle rule off the prefix; read the column instead. (The ZIP export
        // groups by the column, which is why its folders are right even when the prefix is not.)
        var documentGuid = Guid.NewGuid().ToString("N");
        var ext = FileSignatureInspector.ExtensionForMimeType(mimeType);
        var objectPath = $"{userId}/{taxYear}/{documentGuid}{ext}";

        try
        {
            await _store.UploadAsync(objectPath, fileData, mimeType, ct);
        }
        catch (DocumentVaultStoreException ex)
        {
            _logger.LogError(ex, "Could not upload document {ObjectPath} to GCS.", objectPath);
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.StorageUnavailable, Message: "Document storage is temporarily unavailable.");
        }

        var retentionUntil = DocumentRetentionService.RetentionUntilFor(taxYear);

        var doc = new VaultDocument
        {
            UserId = userId,
            StorageObjectPath = objectPath,
            OriginalFileName = originalFileName,
            ContentType = mimeType,
            SizeBytes = fileData.LongLength,
            Sha256 = sha256,
            TaxYear = taxYear,
            ReliefCategory = reliefCategory,
            Amount = extraction.Amount,
            AmountCurrency = extraction.Currency,
            AmountStatus = extraction.Status,
            AmountConfidence = extraction.Confidence,
            AmountExtractionMessage = extraction.Message,
            TransactionId = transactionId,
            // Stays a UTC instant, deliberately: FinancialClock is for date-based financial behaviour
            // (which cycle, which tax year), and this is a point in time that is ordered and compared.
            UploadedAt = DateTime.UtcNow,
            RetentionUntil = retentionUntil,
            ClientKey = clientKey
        };

        try
        {
            return await InsertUploadedDocumentAsync(doc, ct);
        }
        finally
        {
            // Asked of the row itself rather than of how the call ended: once it is saved, the object
            // must stay whatever else went wrong on the way out.
            if (_context.Entry(doc).State != EntityState.Unchanged) await DiscardUploadedObjectAsync(objectPath);
        }
    }

    /// <summary>
    /// Files the row for an object that is already in storage. Reading the amount and storing the
    /// bytes take seconds, and neither may hold a lock, so everything the first checks decided can
    /// have changed by now: a retry of this same upload may have finished, another upload may have
    /// used the remaining space, or the category may have been deleted. They are asked again here,
    /// under the account's lock, where the answers cannot change before the insert.
    /// </summary>
    private async Task<DocumentVaultCreateResult> InsertUploadedDocumentAsync(VaultDocument doc, CancellationToken ct)
    {
        await using var vaultLock = await AcquireVaultLockAsync(ct);

        if (await FindIdByClientKeyAsync(doc.ClientKey, ct) is { } winnerId)
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.Created, winnerId);
        }
        if (await ExceedsQuotaAsync(doc.SizeBytes, ct))
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.QuotaExceeded, Message: "Storage quota exceeded.");
        }
        if (!await IsReliefCategoryConfiguredAsync(doc.TaxYear, doc.ReliefCategory!, ct))
        {
            return new DocumentVaultCreateResult(DocumentVaultCreateStatus.InvalidMetadata, Message: ReliefCategoryNotConfiguredMessage);
        }

        _context.VaultDocuments.Add(doc);
        await _context.SaveChangesAsync(ct);
        return new DocumentVaultCreateResult(DocumentVaultCreateStatus.Created, doc.Id);
    }

    private async Task<int?> FindIdByClientKeyAsync(string? clientKey, CancellationToken ct) => clientKey == null
        ? null
        : await _context.VaultDocuments
            .Where(document => document.ClientKey == clientKey)
            .Select(document => (int?)document.Id)
            .FirstOrDefaultAsync(ct);

    private async Task<bool> ExceedsQuotaAsync(long incomingBytes, CancellationToken ct) =>
        await _context.VaultDocuments.SumAsync(document => document.SizeBytes, ct) + incomingBytes
            > _options.CurrentValue.MaxTotalBytesPerUser;

    /// <summary>
    /// Serializes the vault writes that decide something from what the account already holds. Never
    /// held across a storage or AI call.
    /// </summary>
    private Task<IAsyncDisposable> AcquireVaultLockAsync(CancellationToken ct) =>
        PostgresAdvisoryLock.AcquireAsync(_context, $"financial-app:vault:{_context.RequireCurrentUserId()}", ct);

    private async Task DiscardUploadedObjectAsync(string objectPath)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _store.DeleteIfExistsAsync(objectPath, cleanup.Token);
        }
        catch (Exception cleanupEx) when (cleanupEx is DocumentVaultStoreException or OperationCanceledException)
        {
            _logger.LogError(cleanupEx, "Failed to remove GCS object {ObjectPath} whose document was not saved.", objectPath);
        }
    }

    /// <summary>
    /// Deleting a document, reporting which of the three things happened. <see cref="DocumentDeleteOutcome.AlreadyGone"/>
    /// is not an error — a replayed request must still succeed — but it is not a deletion either, and
    /// collapsing the two into `true` meant a bulk result counted rows nobody had just removed.
    /// </summary>
    public async Task<DocumentDeleteOutcome> DeleteAsync(int id, CancellationToken ct = default)
    {
        var doc = await _context.VaultDocuments.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc == null)
        {
            return DocumentDeleteOutcome.AlreadyGone;
        }

        try
        {
            // Not cancellable: once the object may be gone, the row has to go with it.
            await _store.DeleteIfExistsAsync(doc.StorageObjectPath, CancellationToken.None);
        }
        catch (DocumentVaultStoreException ex)
        {
            _logger.LogError(ex, "Failed to delete GCS object {ObjectPath} for VaultDocument {Id}.", doc.StorageObjectPath, doc.Id);
            return DocumentDeleteOutcome.StorageFailed;
        }

        await RemoveRowsAsync([doc]);
        return DocumentDeleteOutcome.Deleted;
    }

    /// <summary>
    /// Removes the rows of documents whose stored object is already gone. A row left behind opens to
    /// nothing and makes its whole tax year refuse to export, so this neither stops when the client
    /// hangs up nor gives up because another request removed one of the same rows first.
    /// </summary>
    private async Task RemoveRowsAsync(IReadOnlyCollection<VaultDocument> documents)
    {
        _context.VaultDocuments.RemoveRange(documents);
        while (true)
        {
            try
            {
                await _context.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (
                ex.Entries.Count > 0 && ex.Entries.All(entry => entry.Entity is VaultDocument))
            {
                foreach (var entry in ex.Entries) entry.State = EntityState.Detached;
            }
        }
    }

    public async Task<(List<VaultDocumentDto> Items, int TotalCount)> ListAsync(
        int? taxYear,
        string? transactionId,
        string? reliefCategory,
        string? sort,
        int skip,
        int take,
        CancellationToken ct = default,
        string? amountStatus = null)
    {
        var query = _context.VaultDocuments.AsNoTracking().AsQueryable();

        if (taxYear.HasValue)
        {
            query = query.Where(d => d.TaxYear == taxYear.Value);
        }

        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            query = query.Where(d => d.TransactionId == transactionId);
        }

        if (!string.IsNullOrWhiteSpace(reliefCategory))
        {
            // The client sends one or more categories joined by commas so a single filter
            // (documents in category A OR category B) round-trips through one query param.
            var categories = reliefCategory
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
            if (categories.Count > 0)
            {
                query = query.Where(d => d.ReliefCategory != null && categories.Contains(d.ReliefCategory));
            }
        }

        if (!string.IsNullOrWhiteSpace(amountStatus))
        {
            query = query.Where(d => d.AmountStatus == amountStatus);
        }

        var totalCount = await query.CountAsync(ct);

        var normalizedSort = sort?.Trim().ToLowerInvariant();
        IOrderedQueryable<VaultDocument> orderedQuery = normalizedSort switch
        {
            "uploaded-asc" => query.OrderBy(d => d.UploadedAt).ThenBy(d => d.Id),
            "name-asc" => query.OrderBy(d => d.OriginalFileName).ThenByDescending(d => d.UploadedAt).ThenByDescending(d => d.Id),
            "name-desc" => query.OrderByDescending(d => d.OriginalFileName).ThenByDescending(d => d.UploadedAt).ThenByDescending(d => d.Id),
            "amount-desc" => query.OrderByDescending(d => d.Amount ?? 0m).ThenByDescending(d => d.UploadedAt).ThenByDescending(d => d.Id),
            "amount-asc" => query.OrderBy(d => d.Amount ?? 0m).ThenByDescending(d => d.UploadedAt).ThenByDescending(d => d.Id),
            _ => query.OrderByDescending(d => d.UploadedAt).ThenByDescending(d => d.Id),
        };

        var items = await orderedQuery
            .Skip(skip)
            .Take(take)
            .Select(d => new VaultDocumentDto(
                d.Id,
                d.OriginalFileName,
                d.ContentType,
                d.SizeBytes,
                d.TaxYear,
                d.ReliefCategory,
                d.Amount,
                d.AmountCurrency,
                d.AmountStatus,
                d.AmountConfidence,
                d.AmountExtractionMessage,
                d.TransactionId,
                d.UploadedAt,
                d.RetentionUntil))
            .ToListAsync(ct);

        return (items, totalCount);
    }

    public async Task<List<int>> GetAvailableTaxYearsAsync(CancellationToken ct = default)
    {
        var years = await _context.VaultDocuments.AsNoTracking()
            .Select(document => document.TaxYear).Distinct().ToListAsync(ct);
        // Include configured years even after their final document is removed, but only as far back
        // as a document can still be filed. Older years used to stay on the list for good.
        var currentYear = _financialClock.Today.Year;
        var first = await ConfiguredTaxYears().Select(y => (int?)y).MinAsync(ct);
        if (first is > 0 && first <= currentYear)
        {
            var firstOffered = Math.Max(first.Value, currentYear - TaxYearLookbackYears);
            years.AddRange(Enumerable.Range(firstOffered, currentYear - firstOffered + 1));
        }
        return years.Distinct().OrderDescending().ToList();
    }

    public async Task<DocumentVaultUsage> GetUsageAsync(CancellationToken ct = default)
    {
        var aggregate = await _context.VaultDocuments
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(group => new { TotalBytes = group.Sum(document => document.SizeBytes), Count = group.Count() })
            .FirstOrDefaultAsync(ct);

        return new DocumentVaultUsage(
            aggregate?.TotalBytes ?? 0,
            aggregate?.Count ?? 0,
            _options.CurrentValue.MaxTotalBytesPerUser);
    }

    public DocumentVaultConstraints GetConstraints()
    {
        var options = _options.CurrentValue;
        return new(
            options.MaxDocumentBytes,
            options.MaxBulkDocuments,
            options.MaxTotalBytesPerUser,
            AcceptedUploadTypesInOrder);
    }

}
