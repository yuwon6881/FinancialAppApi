using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>
/// What a vault write does when something else changed the account while it was talking to storage.
/// The second request is simulated from inside the store, on its own context over the same database,
/// which is exactly the window the real ones overlap in. The database locks themselves only exist on
/// PostgreSQL; <c>VaultDocumentCheck</c> in the performance project races real requests there.
/// </summary>
public sealed class DocumentVaultConcurrencyTests
{
    private static readonly byte[] Pdf = "%PDF-1.7 receipt"u8.ToArray();
    private static readonly int CurrentYear = FinancialClock.Utc.Today.Year;

    [Fact]
    public async Task CreateAsync_ReturnsTheRetryThatWonAndKeepsOnlyItsFile()
    {
        await using var database = await VaultDatabase.CreateAsync();
        var store = new InterceptingStore();
        store.OnUpload = async () =>
        {
            await using var other = database.NewContext();
            other.VaultDocuments.Add(Document(7, clientKey: "upload-1"));
            await other.SaveChangesAsync();
        };

        await using var context = database.NewContext();
        var result = await NewService(context, store).CreateAsync(
            "receipt.pdf", Pdf, CurrentYear, null, "upload-1", "lifestyle");

        Assert.Equal(DocumentVaultCreateStatus.Created, result.Status);
        Assert.Equal(7, result.DocumentId);
        Assert.Equal(1, await context.VaultDocuments.CountAsync());
        Assert.Empty(store.Objects);
    }

    [Fact]
    public async Task CreateAsync_RefusesAnUploadWhoseSpaceWasUsedMeanwhile()
    {
        await using var database = await VaultDatabase.CreateAsync();
        var store = new InterceptingStore();
        store.OnUpload = async () =>
        {
            await using var other = database.NewContext();
            other.VaultDocuments.Add(Document(7, sizeBytes: 95));
            await other.SaveChangesAsync();
        };

        await using var context = database.NewContext();
        var result = await NewService(context, store, maxTotalBytes: 100).CreateAsync(
            "receipt.pdf", Pdf, CurrentYear, null, null, "lifestyle");

        Assert.Equal(DocumentVaultCreateStatus.QuotaExceeded, result.Status);
        Assert.Empty(store.Objects);
    }

    [Fact]
    public async Task CreateAsync_RefusesACategoryDeletedMeanwhile()
    {
        await using var database = await VaultDatabase.CreateAsync();
        var store = new InterceptingStore();
        store.OnUpload = async () =>
        {
            await using var other = database.NewContext();
            await NewService(other, new FakeDocumentVaultStore()).DeleteReliefCategoryAsync(CurrentYear, "lifestyle");
        };

        await using var context = database.NewContext();
        var result = await NewService(context, store).CreateAsync(
            "receipt.pdf", Pdf, CurrentYear, null, null, "lifestyle");

        Assert.Equal(DocumentVaultCreateStatus.InvalidMetadata, result.Status);
        Assert.Empty(store.Objects);
        Assert.Empty(await context.VaultDocuments.ToListAsync());
    }

    [Fact]
    public async Task DeleteManyAsync_RemovesEveryRowWhenAnotherRequestTookOneFirst()
    {
        // One row already gone used to fail the whole save, after every file had been deleted: the
        // rows left behind opened to nothing and stopped their year from being exported.
        await using var database = await VaultDatabase.CreateAsync(Document(1), Document(2), Document(3));
        var store = new InterceptingStore();
        store.OnDelete = async () =>
        {
            await using var other = database.NewContext();
            other.VaultDocuments.Remove(await other.VaultDocuments.SingleAsync(document => document.Id == 2));
            await other.SaveChangesAsync();
        };

        await using var context = database.NewContext();
        var results = await NewService(context, store).DeleteManyAsync([1, 2, 3]);

        Assert.All(results, result => Assert.Equal(DocumentDeleteOutcome.Deleted, result.Outcome));
        await using var after = database.NewContext();
        Assert.Empty(await after.VaultDocuments.ToListAsync());
    }

    [Fact]
    public async Task DeleteAsync_FinishesWhenTheClientHangsUpOrAnotherRequestWins()
    {
        await using var database = await VaultDatabase.CreateAsync(Document(1), Document(2));
        using var request = new CancellationTokenSource();
        var store = new InterceptingStore { OnDelete = () => { request.Cancel(); return Task.CompletedTask; } };

        await using (var context = database.NewContext())
        {
            Assert.Equal(DocumentDeleteOutcome.Deleted, await NewService(context, store).DeleteAsync(1, request.Token));
        }

        store.OnDelete = async () =>
        {
            await using var other = database.NewContext();
            other.VaultDocuments.Remove(await other.VaultDocuments.SingleAsync(document => document.Id == 2));
            await other.SaveChangesAsync();
        };
        await using (var context = database.NewContext())
        {
            Assert.Equal(DocumentDeleteOutcome.Deleted, await NewService(context, store).DeleteAsync(2));
        }

        await using var after = database.NewContext();
        Assert.Empty(await after.VaultDocuments.ToListAsync());
    }

    private static DocumentVaultService NewService(AppDbContext context, IDocumentVaultStore store, long maxTotalBytes = 1_000_000) =>
        new(
            context,
            store,
            new FixedOptionsMonitor<DocumentVaultOptions>(new DocumentVaultOptions { MaxTotalBytesPerUser = maxTotalBytes }),
            NullLogger<DocumentVaultService>.Instance);

    private static VaultDocument Document(int id, string? clientKey = null, long sizeBytes = 10) => new()
    {
        Id = id,
        UserId = "test-user",
        OriginalFileName = $"{id}.pdf",
        StorageObjectPath = $"test-user/{id}.pdf",
        ContentType = "application/pdf",
        Sha256 = $"hash-{id}",
        SizeBytes = sizeBytes,
        TaxYear = CurrentYear,
        ReliefCategory = "medical",
        UploadedAt = DateTime.UtcNow,
        RetentionUntil = new DateOnly(CurrentYear + 7, 12, 31),
        ClientKey = clientKey,
    };

    private sealed class VaultDatabase : IAsyncDisposable
    {
        private readonly DbContextOptions<AppDbContext> _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        public static async Task<VaultDatabase> CreateAsync(params VaultDocument[] documents)
        {
            var database = new VaultDatabase();
            await using var context = database.NewContext();
            context.AppUsers.Add(new AppUser { Id = "test-user", Username = "test", PasswordHash = "hash" });
            context.TaxReliefCategoryLimits.AddRange(
                new TaxReliefCategoryLimit { UserId = "test-user", CategoryId = "lifestyle", Name = "Lifestyle", Limit = 2500m, TaxYear = CurrentYear },
                new TaxReliefCategoryLimit { UserId = "test-user", CategoryId = "medical", Name = "Medical", Limit = 8000m, TaxYear = CurrentYear });
            context.VaultDocuments.AddRange(documents);
            await context.SaveChangesAsync();
            return database;
        }

        public AppDbContext NewContext()
        {
            var context = new AppDbContext(_options);
            context.SetCurrentUser("test-user");
            return context;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Runs a hook once, in the middle of the first upload or delete.</summary>
    private sealed class InterceptingStore : IDocumentVaultStore
    {
        private int _deletes;

        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public Func<Task>? OnUpload { get; set; }
        public Func<Task>? OnDelete { get; set { field = value; _deletes = 0; } }
        public bool IsConfigured => true;

        public async Task UploadAsync(string objectPath, byte[] data, string contentType, CancellationToken ct = default)
        {
            Objects[objectPath] = data;
            if (OnUpload != null) await OnUpload();
        }

        public Task<byte[]?> DownloadAsync(string objectPath, CancellationToken ct = default) =>
            Task.FromResult(Objects.GetValueOrDefault(objectPath));

        public Task<bool> DownloadToAsync(string objectPath, Stream destination, CancellationToken ct = default) =>
            Task.FromResult(false);

        public async Task DeleteIfExistsAsync(string objectPath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (Objects) Objects.Remove(objectPath);
            if (Interlocked.Increment(ref _deletes) == 1 && OnDelete != null) await OnDelete();
        }
    }
}
