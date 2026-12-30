using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

/// <summary>Limits several reliefs share, year by year, seen from a fixed day in 2026.</summary>
public sealed class TaxReliefSharedCapTests
{
    [Fact]
    public async Task ACap_GroupsItsReliefsAndKeepsTheirOwnLimits()
    {
        await using var context = NewContext((2026, "a", 400m), (2026, "b", 300m), (2026, "c", 100m));
        var service = NewService(context);

        var saved = await service.AddSharedCapAsync(2026, "cap-1", "  Together ", 500m, ["b", "a", "gone"]);

        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, saved.Status);
        Assert.Equal("Together", saved.Cap!.Name);
        Assert.Equal(["a", "b"], saved.Cap.CategoryIds);
        var overview = await service.GetTaxYearOverviewAsync(2026);
        var cap = Assert.Single(overview.SharedCaps);
        Assert.Equal(("cap-1", 500m), (cap.Id, cap.Limit));
        Assert.Equal(["a", "b"], cap.CategoryIds);
        Assert.Equal([400m, 300m, 100m], overview.ReliefCategories.Select(category => category.Limit));
    }

    [Fact]
    public async Task SendingTheSameCapTwice_KeepsOne()
    {
        await using var context = NewContext((2026, "a", 400m), (2026, "b", 300m));
        var service = NewService(context);
        await service.AddSharedCapAsync(2026, "cap-1", "Together", 500m, ["a", "b"]);

        var again = await service.AddSharedCapAsync(2026, "cap-1", "Together", 500m, ["a", "b"]);

        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, again.Status);
        Assert.Equal(["a", "b"], again.Cap!.CategoryIds);
        Assert.Equal(1, await context.TaxReliefSharedCaps.CountAsync());
    }

    [Fact]
    public async Task AnEditedCap_KeepsWhatAnotherDeviceChangedMeanwhile()
    {
        await using var context = NewContext((2026, "a", 400m), (2026, "b", 300m), (2026, "c", 100m));
        var service = NewService(context);
        await service.AddSharedCapAsync(2026, "cap-1", "Together", 500m, ["a", "b"]);
        var seen = new TaxReliefSharedCapSeen("Together", 500m, ["b", "a"]);
        await service.UpdateSharedCapAsync(2026, "cap-1", "Together", 600m, ["a", "b", "c"]);

        var renamed = await service.UpdateSharedCapAsync(2026, "cap-1", "Family", 500m, ["a", "b"], default, seen);

        Assert.Equal(("Family", 600m), (renamed.Cap!.Name, renamed.Cap.Limit));
        Assert.Equal(["a", "b", "c"], renamed.Cap.CategoryIds);
    }

    [Fact]
    public async Task ARelief_CountsTowardsOneCapAtMost()
    {
        await using var context = NewContext((2026, "a", 400m), (2026, "b", 300m), (2026, "c", 100m));
        var service = NewService(context);
        await service.AddSharedCapAsync(2026, "cap-1", "First", 500m, ["a", "b"]);
        await service.AddSharedCapAsync(2026, "cap-2", "Second", 200m, ["b", "c"]);

        var caps = (await service.GetTaxYearOverviewAsync(2026)).SharedCaps;
        Assert.Equal(["a"], caps[0].CategoryIds);
        Assert.Equal(["b", "c"], caps[1].CategoryIds);

        var updated = await service.UpdateSharedCapAsync(2026, "cap-2", "Second", 250m, ["c"]);
        Assert.Equal(["c"], updated.Cap!.CategoryIds);
        Assert.Null((await context.TaxReliefCategoryLimits.AsNoTracking().SingleAsync(row => row.CategoryId == "b")).SharedCapId);
    }

    [Fact]
    public async Task ChangingThisYear_LeavesEarlierYearsAsTheyWere()
    {
        await using var context = NewContext((2025, "a", 400m), (2025, "b", 300m));
        var service = NewService(context);
        await service.AddSharedCapAsync(2025, "cap-1", "Together", 500m, ["a", "b"]);
        // Freezing 2026 when 2025 changed gave it the rules as they stood, which had no cap.
        Assert.Empty((await service.GetTaxYearOverviewAsync(2026)).SharedCaps);

        await service.AddSharedCapAsync(2026, "cap-2", "This year", 600m, ["a", "b"]);
        // Next year has nothing of its own, so it follows this one until it is changed.
        Assert.Equal(600m, Assert.Single((await service.GetTaxYearOverviewAsync(2027)).SharedCaps).Limit);
        await service.UpdateSharedCapAsync(2027, "cap-2", "Next year", 700m, ["a"]);

        Assert.Equal(("cap-1", 500m), await OnlyCapAsync(service, 2025));
        Assert.Equal(("cap-2", 600m), await OnlyCapAsync(service, 2026));
        Assert.Equal(("cap-2", 700m), await OnlyCapAsync(service, 2027));
        Assert.Equal(2, Assert.Single((await service.GetTaxYearOverviewAsync(2026)).SharedCaps).CategoryIds.Count);
    }

    [Fact]
    public async Task ChangingAPastYear_LeavesTheYearsAfterItAsTheyWere()
    {
        await using var context = NewContext((2023, "a", 400m), (2023, "b", 300m));
        context.TaxReliefSharedCaps.Add(new TaxReliefSharedCap { UserId = "test-user", CapId = "cap-1", Name = "Together", Limit = 500m, TaxYear = 2023 });
        foreach (var row in context.TaxReliefCategoryLimits) row.SharedCapId = "cap-1";
        await context.SaveChangesAsync();
        var service = NewService(context);

        Assert.Equal(TaxReliefCategoryMutationStatus.Saved, (await service.DeleteSharedCapAsync(2024, "cap-1")).Status);

        Assert.Equal(("cap-1", 500m), await OnlyCapAsync(service, 2023));
        Assert.Empty((await service.GetTaxYearOverviewAsync(2024)).SharedCaps);
        Assert.Equal(2, (await service.GetReliefCategoriesAsync(2024)).Count);
        foreach (var later in new[] { 2025, 2026, 2027 })
        {
            var cap = Assert.Single((await service.GetTaxYearOverviewAsync(later)).SharedCaps);
            Assert.Equal(["a", "b"], cap.CategoryIds);
        }
    }

    [Fact]
    public async Task EditingAReliefOfAYearThatInherits_BringsItsCapAlong()
    {
        await using var context = NewContext((2025, "a", 400m), (2025, "b", 300m), (2025, "c", 100m));
        context.TaxReliefSharedCaps.Add(new TaxReliefSharedCap { UserId = "test-user", CapId = "cap-1", Name = "Together", Limit = 500m, TaxYear = 2025 });
        foreach (var row in context.TaxReliefCategoryLimits.Where(row => row.CategoryId != "c")) row.SharedCapId = "cap-1";
        await context.SaveChangesAsync();
        var service = NewService(context);

        await service.UpdateReliefCategoryAsync(2026, "a", "a", 450m);
        Assert.Equal(["a", "b"], Assert.Single((await service.GetTaxYearOverviewAsync(2026)).SharedCaps).CategoryIds);

        // Next year inherits too, and a delete there copies everything but the deleted relief.
        await service.DeleteReliefCategoryAsync(2027, "a");
        Assert.Equal(["b"], Assert.Single((await service.GetTaxYearOverviewAsync(2027)).SharedCaps).CategoryIds);
        Assert.Equal(["a", "b"], Assert.Single((await service.GetTaxYearOverviewAsync(2026)).SharedCaps).CategoryIds);
        Assert.Equal(["a", "b"], Assert.Single((await service.GetTaxYearOverviewAsync(2025)).SharedCaps).CategoryIds);

        // Undoing that delete names the cap the relief was under. A cap that is gone is not joined.
        await service.AddReliefCategoryAsync(2027, "a", 450m, "cap-1");
        await service.AddReliefCategoryAsync(2027, "d", 10m, "no-such-cap");
        Assert.Equal(["b", "a"], Assert.Single((await service.GetTaxYearOverviewAsync(2027)).SharedCaps).CategoryIds);
        Assert.Null((await context.TaxReliefCategoryLimits.AsNoTracking().SingleAsync(row => row.CategoryId == "d")).SharedCapId);
    }

    [Fact]
    public async Task WhatACapCannotBe_IsRefusedAndChangesNothing()
    {
        await using var context = NewContext((2025, "a", 400m), (2025, "b", 300m));
        var service = NewService(context);
        await service.AddSharedCapAsync(2026, "cap-1", "Together", 500m, ["a"]);
        var rows = await context.TaxReliefCategoryLimits.CountAsync();

        async Task RefusedAsync(TaxReliefCategoryMutationStatus expected, Task<TaxReliefSharedCapMutationResult> attempt) =>
            Assert.Equal(expected, (await attempt).Status);
        await RefusedAsync(TaxReliefCategoryMutationStatus.Duplicate, service.AddSharedCapAsync(2026, "cap-2", "together", 5m, ["b"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.Invalid, service.AddSharedCapAsync(2026, "cap-2", "Empty", 5m, []));
        await RefusedAsync(TaxReliefCategoryMutationStatus.Invalid, service.AddSharedCapAsync(2026, "cap-2", "Unknown", 5m, ["gone"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.Invalid, service.AddSharedCapAsync(2026, "cap-2", "Zero", 0m, ["b"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.Invalid, service.AddSharedCapAsync(2026, "cap 2", "Bad id", 5m, ["b"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.Invalid, service.AddSharedCapAsync(2028, "cap-2", "Too early", 5m, ["b"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.NotFound, service.UpdateSharedCapAsync(2026, "cap-9", "Missing", 5m, ["b"]));
        await RefusedAsync(TaxReliefCategoryMutationStatus.NotFound, service.DeleteSharedCapAsync(2026, "cap-9"));

        Assert.Equal(1, await context.TaxReliefSharedCaps.CountAsync());
        Assert.Equal(rows, await context.TaxReliefCategoryLimits.CountAsync());
    }

    private static async Task<(string Id, decimal Limit)> OnlyCapAsync(DocumentVaultService service, int year)
    {
        var cap = Assert.Single((await service.GetTaxYearOverviewAsync(year)).SharedCaps);
        return (cap.Id, cap.Limit);
    }

    private static AppDbContext NewContext(params (int Year, string Id, decimal Limit)[] categories)
    {
        var context = TestHelpers.NewInMemoryContext("test-user");
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "test", PasswordHash = "hash" });
        context.TaxReliefCategoryLimits.AddRange(categories.Select(category => new TaxReliefCategoryLimit
        {
            UserId = "test-user",
            CategoryId = category.Id,
            Name = category.Id,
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
