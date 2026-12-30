using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>
/// What only a real database can say about the vault: that the columns are wide enough for the
/// values the app stores in them, and that its per-account lock keeps simultaneous uploads apart.
/// EF InMemory enforces no column length and has no advisory locks.
/// </summary>
internal static class VaultDocumentCheck
{
    private const string UserId = "vault-owner";
    private const string MigrationBeforeWidening = "20261221035804_RebuildCycleBalancesForStabilityIou";
    private static readonly byte[] Pdf = "%PDF-1.7 receipt"u8.ToArray();

    internal static async Task VerifyAsync(DbContextOptions<AppDbContext> options)
    {
        var taxYear = DateTime.UtcNow.Year;
        await using (var context = NewContext(options))
        {
            context.AppUsers.Add(new AppUser { Id = UserId, Username = UserId, PasswordHash = "performance-only" });
            await context.SaveChangesAsync();
            context.TaxReliefCategoryLimits.Add(new TaxReliefCategoryLimit
            {
                UserId = UserId, CategoryId = "lifestyle", Name = "Lifestyle", Limit = 2500m, TaxYear = taxYear,
            });
            await context.SaveChangesAsync();
        }

        await VerifyForeignReceiptAsync(options, taxYear);
        await VerifySimultaneousUploadsAsync(options, taxYear);
        await VerifySimultaneousCategoriesAsync(options, taxYear);
        await VerifySharedCapsAsync(options, taxYear);
        await VerifyRollbackAsync(options);
    }

    private static async Task VerifyForeignReceiptAsync(DbContextOptions<AppDbContext> options, int taxYear)
    {
        await using var context = NewContext(options);
        var result = await NewService(context, new CountingStore()).CreateAsync(
            "hotel.pdf", Pdf, taxYear, null, null, "lifestyle", amountOverride: 120m, amountCurrencyOverride: "OTHER");
        Require(result.Status == DocumentVaultCreateStatus.Created, $"A receipt in another currency was not saved: {result.Status}.");

        var document = await context.VaultDocuments.SingleAsync(candidate => candidate.Id == result.DocumentId);
        document.DetachedFromTransactionId = new string('x', 450);
        await context.SaveChangesAsync();
    }

    private static async Task VerifySimultaneousUploadsAsync(DbContextOptions<AppDbContext> options, int taxYear)
    {
        var store = new CountingStore();
        var retries = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var context = NewContext(options);
            return await NewService(context, store).CreateAsync(
                "receipt.pdf", Pdf, taxYear, null, "one-upload", "lifestyle");
        }));
        Require(retries.All(result => result.Status == DocumentVaultCreateStatus.Created), "A repeated upload was refused.");
        Require(retries.Select(result => result.DocumentId).Distinct().Count() == 1, "One upload sent several times became several documents.");
        Require(store.Kept == 1, $"One upload sent several times left {store.Kept} files in storage.");

        long used;
        await using (var context = NewContext(options))
        {
            used = await context.VaultDocuments.SumAsync(document => document.SizeBytes);
        }
        var roomForTwo = used + (Pdf.Length * 2);
        var competing = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var context = NewContext(options);
            return await NewService(context, new CountingStore(), roomForTwo).CreateAsync(
                "receipt.pdf", Pdf, taxYear, null, null, "lifestyle");
        }));
        Require(competing.Count(result => result.Status == DocumentVaultCreateStatus.Created) == 2, "Simultaneous uploads went past the storage limit.");
    }

    /// <summary>One relief sent several times at once is one relief; the same name with another limit is refused.</summary>
    private static async Task VerifySimultaneousCategoriesAsync(DbContextOptions<AppDbContext> options, int taxYear)
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var context = NewContext(options);
            return await NewService(context, new CountingStore()).AddReliefCategoryAsync(taxYear, "Sports", 1000m);
        }));
        Require(results.All(result => result.Status == TaxReliefCategoryMutationStatus.Saved)
            && results.Select(result => result.Category!.Id).Distinct().Count() == 1,
            "One relief category sent several times did not settle on one.");

        await using var context = NewContext(options);
        Require(await context.TaxReliefCategoryLimits.CountAsync(row => row.TaxYear == taxYear && row.Name == "Sports") == 1,
            "One relief category sent several times was stored more than once.");
        var another = await NewService(context, new CountingStore()).AddReliefCategoryAsync(taxYear, "Sports", 900m);
        Require(another.Status == TaxReliefCategoryMutationStatus.Duplicate, "A second relief category took a name already in use.");
    }

    /// <summary>One cap sent several times at once is one cap, and a refresh on another device sees it.</summary>
    private static async Task VerifySharedCapsAsync(DbContextOptions<AppDbContext> options, int taxYear)
    {
        var before = await RevisionAsync(options);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var context = NewContext(options);
            return await NewService(context, new CountingStore()).AddSharedCapAsync(
                taxYear, "one-cap", "Together", 3000m, ["lifestyle", "sports"]);
        }));
        Require(results.All(result => result is { Status: TaxReliefCategoryMutationStatus.Saved, Cap.CategoryIds.Count: 2 }),
            "A repeated shared cap was refused.");
        Require(await RevisionAsync(options) == before + 1, "Adding a shared cap did not bump the revision exactly once.");

        // Only the cap's own row changes here, so this is the new table's trigger and no other.
        await using (var context = NewContext(options))
        {
            await NewService(context, new CountingStore()).UpdateSharedCapAsync(taxYear, "one-cap", "Together", 3500m, ["lifestyle", "sports"]);
        }
        Require(await RevisionAsync(options) == before + 2, "Changing a shared cap did not bump the revision.");
    }

    private static async Task<long> RevisionAsync(DbContextOptions<AppDbContext> options)
    {
        await using var context = NewContext(options);
        return await context.Database
            .SqlQuery<long>($"""SELECT "Revision" AS "Value" FROM "FinancialDataRevisions" WHERE "UserId" = {UserId}""")
            .SingleAsync();
    }

    /// <summary>The migration has to undo itself over data the narrower columns cannot hold.</summary>
    private static async Task VerifyRollbackAsync(DbContextOptions<AppDbContext> options)
    {
        await using var context = NewContext(options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(MigrationBeforeWidening);
        await migrator.MigrateAsync();
        var foreign = await context.VaultDocuments.AsNoTracking().SingleAsync(document => document.OriginalFileName == "hotel.pdf");
        Require(foreign is { Amount: null, AmountStatus: "NotFound", DetachedFromTransactionId: null },
            "Rolling the vault columns back turned a foreign amount into ringgit.");
    }

    private static AppDbContext NewContext(DbContextOptions<AppDbContext> options)
    {
        var context = new AppDbContext(options);
        context.SetCurrentUser(UserId);
        return context;
    }

    private static DocumentVaultService NewService(AppDbContext context, IDocumentVaultStore store, long maxTotalBytes = 1_000_000) =>
        new(
            context,
            store,
            new FixedOptions(new DocumentVaultOptions { MaxTotalBytesPerUser = maxTotalBytes }),
            NullLogger<DocumentVaultService>.Instance);

    private static void Require(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private sealed class FixedOptions(DocumentVaultOptions value) : IOptionsMonitor<DocumentVaultOptions>
    {
        public DocumentVaultOptions CurrentValue => value;
        public DocumentVaultOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<DocumentVaultOptions, string?> listener) => null;
    }

    /// <summary>Remembers which objects were kept. The pause makes every upload overlap the others.</summary>
    private sealed class CountingStore : IDocumentVaultStore
    {
        private readonly HashSet<string> _objects = new(StringComparer.Ordinal);

        public bool IsConfigured => true;
        public int Kept { get { lock (_objects) return _objects.Count; } }

        public async Task UploadAsync(string objectPath, byte[] data, string contentType, CancellationToken ct = default)
        {
            await Task.Delay(50, ct);
            lock (_objects) _objects.Add(objectPath);
        }

        public Task<byte[]?> DownloadAsync(string objectPath, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public Task<bool> DownloadToAsync(string objectPath, Stream destination, CancellationToken ct = default) => Task.FromResult(false);

        public Task DeleteIfExistsAsync(string objectPath, CancellationToken ct = default)
        {
            lock (_objects) _objects.Remove(objectPath);
            return Task.CompletedTask;
        }
    }
}
