using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>Which tax years relief limits can be read and set up for, seen from a fixed day in 2026.</summary>
public sealed class TaxReliefYearTests
{
    [Fact]
    public async Task NextYearsLimits_CanBeSetUpAheadWithoutAcceptingItsDocuments()
    {
        await using var context = NewContext((2026, "lifestyle", "Lifestyle", 2500m));
        var service = NewService(context);

        Assert.Equal(2027, service.MaxConfigurableTaxYear);
        var preview = Assert.Single(await service.GetReliefCategoriesAsync(2027));
        Assert.True(preview.IsInherited);
        Assert.Equal(2026, preview.InheritedFromYear);

        var saved = await service.UpdateReliefCategoryAsync(2027, "lifestyle", "Lifestyle", 3000m);

        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, saved.Status);
        Assert.Equal(3000m, Assert.Single(await service.GetReliefCategoriesAsync(2027)).Limit);
        Assert.Equal(2500m, Assert.Single(await service.GetReliefCategoriesAsync(2026)).Limit);
        Assert.Equal(TaxReliefCategoryMutationStatus.Invalid, (await service.AddReliefCategoryAsync(2028, "Early", 1m)).Status);
        Assert.False(service.IsTaxYearAllowed(2027));
        var upload = await service.CreateAsync("receipt.pdf", "%PDF-1.7"u8.ToArray(), 2027, null, null, "lifestyle");
        Assert.Equal(DocumentVaultCreateStatus.InvalidMetadata, upload.Status);
        Assert.DoesNotContain(2027, await service.GetAvailableTaxYearsAsync());
    }

    [Fact]
    public async Task ARefusedEdit_LeavesTheYearInheriting()
    {
        await using var context = NewContext((2025, "lifestyle", "Lifestyle", 2500m), (2025, "sports", "Sports", 1000m));
        var service = NewService(context);

        Assert.Equal(TaxReliefCategoryMutationStatus.Duplicate,
            (await service.AddReliefCategoryAsync(2026, "sports", 5m)).Status);
        Assert.Equal(TaxReliefCategoryMutationStatus.Duplicate,
            (await service.UpdateReliefCategoryAsync(2026, "lifestyle", "Sports", 5m)).Status);
        Assert.Equal(TaxReliefCategoryMutationStatus.NotFound,
            (await service.UpdateReliefCategoryAsync(2026, "missing", "Missing", 5m)).Status);

        Assert.False(await context.TaxReliefCategoryLimits.AnyAsync(row => row.TaxYear == 2026));
        Assert.All(await service.GetReliefCategoriesAsync(2026), row => Assert.Equal(2025, row.InheritedFromYear));
    }

    [Fact]
    public async Task AReliefSentAgainAfterALostAnswer_IsTheOneAlreadyThere()
    {
        await using var context = NewContext((2026, "lifestyle", "Lifestyle", 2500m));
        var service = NewService(context);
        var first = await service.AddReliefCategoryAsync(2026, "Sports", 1000m);

        var again = await service.AddReliefCategoryAsync(2026, " Sports ", 1000m);
        var another = await service.AddReliefCategoryAsync(2026, "Sports", 900m);

        Assert.Equal((TaxReliefCategoryMutationStatus.Saved, first.Category!.Id), (again.Status, again.Category!.Id));
        Assert.Equal(TaxReliefCategoryMutationStatus.Duplicate, another.Status);
        Assert.Equal(2, await context.TaxReliefCategoryLimits.CountAsync());
        Assert.Equal(TaxReliefCategoryMutationStatus.Invalid, (await service.AddReliefCategoryAsync(2026, "Tiny", 0.001m)).Status);
    }

    [Fact]
    public async Task AnEditedRelief_KeepsWhatAnotherDeviceChangedMeanwhile()
    {
        await using var context = NewContext((2026, "lifestyle", "Lifestyle", 2500m));
        var service = NewService(context);
        var seen = new TaxReliefCategorySeen("Lifestyle", 2500m);
        await service.UpdateReliefCategoryAsync(2026, "lifestyle", "Lifestyle", 3000m);

        var renamed = await service.UpdateReliefCategoryAsync(2026, "lifestyle", "Books and sports", 2500m, default, seen);

        Assert.Equal(("Books and sports", 3000m), (renamed.Category!.Name, renamed.Category.Limit));
    }

    [Fact]
    public async Task AddingToAnEmptiedYear_ReplacesTheEmptyMarker()
    {
        await using var context = NewContext((2025, "lifestyle", "Lifestyle", 2500m));
        var service = NewService(context);
        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, (await service.DeleteReliefCategoryAsync(2026, "lifestyle")).Status);
        Assert.True(await context.TaxReliefEmptyYears.AnyAsync(row => row.TaxYear == 2026));

        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, (await service.AddReliefCategoryAsync(2026, "Sports", 1000m)).Status);

        Assert.False(await context.TaxReliefEmptyYears.AnyAsync(row => row.TaxYear == 2026));
        Assert.Equal("Sports", Assert.Single(await service.GetReliefCategoriesAsync(2026)).Name);
    }

    [Fact]
    public async Task AvailableYears_StopAtTheFilingWindowUnlessAnOlderYearHoldsDocuments()
    {
        await using var context = NewContext((2009, "lifestyle", "Lifestyle", 2500m));
        context.VaultDocuments.Add(Document(1, 2012));
        await context.SaveChangesAsync();
        var service = NewService(context);

        var years = await service.GetAvailableTaxYearsAsync();
        Assert.Equal([2026, 2025, 2024, 2023, 2022, 2021, 2020, 2019, 2012], years);
        // Still readable: an app opened before this change can be holding one of the years now left out.
        Assert.True(await service.CanReadTaxYearAsync(2010));
    }

    [Fact]
    public async Task Summary_CountsUnassignedDocumentsAndOnlyForeignAmountsItCouldRead()
    {
        await using var context = NewContext((2026, "lifestyle", "Lifestyle", 2500m));
        var foreign = Document(1, 2026, "lifestyle");
        foreign.AmountCurrency = "OTHER";
        foreign.Amount = 40m;
        var unread = Document(2, 2026, "lifestyle");
        unread.AmountCurrency = "OTHER";
        context.VaultDocuments.AddRange(foreign, unread, Document(3, 2026, "retired"), Document(4, 2026));
        await context.SaveChangesAsync();

        var (summary, categories, _) = await NewService(context).GetTaxYearOverviewAsync(2026);

        Assert.Equal(4, summary!.DocumentCount);
        Assert.Equal(2, summary.UnassignedDocumentCount);
        var lifestyle = Assert.Single(summary.Categories);
        Assert.Equal(2, lifestyle.DocumentCount);
        Assert.Equal(1, lifestyle.OtherCurrencyDocumentCount);
        Assert.Equal("lifestyle", Assert.Single(categories).Id);
    }

    private static AppDbContext NewContext(params (int Year, string Id, string Name, decimal Limit)[] categories)
    {
        var context = TestHelpers.NewInMemoryContext("test-user");
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "test", PasswordHash = "hash" });
        context.TaxReliefCategoryLimits.AddRange(categories.Select(category => new TaxReliefCategoryLimit
        {
            UserId = "test-user",
            CategoryId = category.Id,
            Name = category.Name,
            Limit = category.Limit,
            TaxYear = category.Year,
        }));
        context.SaveChanges();
        return context;
    }

    private static DocumentVaultService NewService(AppDbContext context) => new(
        context,
        new FakeDocumentVaultStore(),
        new FixedOptionsMonitor<DocumentVaultOptions>(new DocumentVaultOptions()),
        NullLogger<DocumentVaultService>.Instance,
        new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "Asia/Kuala_Lumpur")),
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 20, 4, 0, 0, TimeSpan.Zero))));

    private static VaultDocument Document(int id, int taxYear, string? reliefCategory = null) => new()
    {
        Id = id,
        UserId = "test-user",
        OriginalFileName = $"{id}.pdf",
        StorageObjectPath = $"test-user/{id}.pdf",
        ContentType = "application/pdf",
        Sha256 = $"hash-{id}",
        SizeBytes = 10,
        TaxYear = taxYear,
        ReliefCategory = reliefCategory,
        UploadedAt = DateTime.UtcNow,
        RetentionUntil = new DateOnly(taxYear + 7, 12, 31),
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
