using System.Net;
using System.Text;
using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public class ReceiptScanProcessorTests
{
    [Theory]
    [InlineData("processing")]
    [InlineData("completed")]
    [InlineData("failed")]
    public async Task ProcessAsync_DoesNotProcessAnAlreadyClaimedJob(string status)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "unchanged"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            Username = "alice",
            Status = status,
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg"
        });
        await context.SaveChangesAsync();
        var configuration = TestHelpers.NewConfiguration();
        var aiClient = new AiClient(new HttpClient(), configuration, NullLogger<AiClient>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            aiClient,
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        var result = await processor.ProcessAsync("scan-1");

        var job = context.ReceiptScanJobs.Single();
        Assert.Equal(
            status == "processing" ? ReceiptScanProcessStatus.InProgress : ReceiptScanProcessStatus.AlreadyFinished,
            result);
        Assert.Equal(status, job.Status);
        Assert.Equal("receipts/scan-1.jpg", job.StorageObjectPath);
        Assert.Equal("unchanged"u8.ToArray(), imageStore.Objects["receipts/scan-1.jpg"]);
    }

    [Fact]
    public async Task ProcessAsync_ReclaimsAStaleProcessingJob()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            Username = "alice",
            Status = "processing",
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg",
            UpdatedAt = DateTime.UtcNow - ReceiptScanProcessor.ProcessingLease - TimeSpan.FromMinutes(1)
        });
        await context.SaveChangesAsync();
        var configuration = TestHelpers.NewConfiguration();
        var aiClient = new AiClient(new HttpClient(), configuration, NullLogger<AiClient>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            aiClient,
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        var result = await processor.ProcessAsync("scan-1");

        var job = context.ReceiptScanJobs.Single();
        Assert.Equal(ReceiptScanProcessStatus.Processed, result);
        Assert.Equal("failed", job.Status);
        Assert.Null(job.StorageObjectPath);
        Assert.Empty(imageStore.Objects);
        Assert.Contains("not configured", job.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessAsync_WhenStorageDownloadFails_RequeuesForRetry()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            Username = "alice",
            Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg"
        });
        await context.SaveChangesAsync();
        var configuration = TestHelpers.NewConfiguration();
        var imageStore = new FakeReceiptImageStore { FailDownloads = true };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(new HttpClient(), configuration, NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        await Assert.ThrowsAsync<ReceiptImageStoreException>(() => processor.ProcessAsync("scan-1"));

        Assert.Equal("queued", context.ReceiptScanJobs.Single().Status);
        Assert.Equal("receipts/scan-1.jpg", context.ReceiptScanJobs.Single().StorageObjectPath);
    }

    [Fact]
    public async Task ProcessAsync_WhenModelReturnsMalformedJson_FailsTheJobAndCleansUpTheImage()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "food",
            UserId = "test-user",
            Name = "Food",
        });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            UserId = "test-user",
            Username = "alice",
            Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        var handler = new DelegateHandler(_ => SuccessResponse("not-json"));
        var aiClient = new AiClient(
            new HttpClient(handler),
            TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
            NullLogger<AiClient>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            aiClient,
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        var result = await processor.ProcessAsync("scan-1");

        Assert.Equal(ReceiptScanProcessStatus.Processed, result);
        var job = context.ReceiptScanJobs.Single();
        Assert.Equal("failed", job.Status);
        Assert.Contains("Could not read the receipt", job.ErrorMessage);
        Assert.Null(job.StorageObjectPath);
        Assert.Empty(imageStore.Objects);
    }

    [Fact]
    public async Task ProcessAsync_WhenCancelledDuringModelCall_LeavesTheClaimedJobForLeaseRecovery()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.TransactionCategories.Add(new TransactionCategory
        {
            Id = "food",
            UserId = "test-user",
            Name = "Food",
        });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            UserId = "test-user",
            Username = "alice",
            Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, ct) =>
        {
            requestStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return SuccessResponse("never reached");
        });
        var aiClient = new AiClient(
            new HttpClient(handler),
            TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
            NullLogger<AiClient>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            aiClient,
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);
        using var cancellation = new CancellationTokenSource();

        var processing = processor.ProcessAsync("scan-1", cancellation.Token);
        await requestStarted.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        var job = context.ReceiptScanJobs.Single();
        Assert.Equal("processing", job.Status);
        Assert.Equal("receipts/scan-1.jpg", job.StorageObjectPath);
        Assert.NotEmpty(imageStore.Objects);
    }

    [Fact]
    public async Task ProcessAsync_ReceiptScanExcludesReservedCategoriesAndNeverReturnsIncome()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        foreach (var name in new[] { "Adjustment", "Food", "Other", "Transfer" })
        {
            context.TransactionCategories.Add(new TransactionCategory
            {
                Id = name.ToLowerInvariant(), UserId = "test-user", Name = name,
            });
        }
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        string? requestJson = null;
        var modelJson = """
            {"description":"Lunch","amount":12,"date":null,"category":"Transfer","ledgerCategory":"Income","confidence":0.9}
            """;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            requestJson = await request.Content!.ReadAsStringAsync(cancellationToken);
            return SuccessResponse(modelJson);
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));

        using var request = JsonDocument.Parse(requestJson!);
        var categoryEnum = request.RootElement.GetProperty("text").GetProperty("format").GetProperty("schema")
            .GetProperty("properties").GetProperty("category").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToList();
        Assert.DoesNotContain("Transfer", categoryEnum);
        Assert.DoesNotContain("Adjustment", categoryEnum);
        using var result = JsonDocument.Parse(context.ReceiptScanJobs.Single().ResultJson!);
        Assert.Equal("Other", result.RootElement.GetProperty("category").GetString());
        Assert.Equal("Essentials", result.RootElement.GetProperty("ledgerCategory").GetString());
    }

    // A receipt is always spending, and the transaction form only offers outflow-capable
    // categories. Offering an inflow-only name gives the model a choice the review form then
    // silently rewrites to Other, throwing away what it actually read off the receipt.
    [Fact]
    public async Task ProcessAsync_ReceiptScanOffersOnlySpendingCategories()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        foreach (var (name, type) in new[]
                 {
                     ("Food", CategoryFlowType.Outflow),
                     ("Gifts", CategoryFlowType.Both),
                     ("Other", CategoryFlowType.Both),
                     ("Salary", CategoryFlowType.Inflow),
                 })
        {
            context.TransactionCategories.Add(new TransactionCategory
            {
                Id = name.ToLowerInvariant(), UserId = "test-user", Name = name, Type = type,
            });
        }
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        string? requestJson = null;
        var modelJson = """
            {"description":"Lunch","amount":12,"date":null,"category":"Food","ledgerCategory":"Essentials","confidence":0.9}
            """;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            requestJson = await request.Content!.ReadAsStringAsync(cancellationToken);
            return SuccessResponse(modelJson);
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));

        using var request = JsonDocument.Parse(requestJson!);
        var categoryEnum = request.RootElement.GetProperty("text").GetProperty("format").GetProperty("schema")
            .GetProperty("properties").GetProperty("category").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToList();
        Assert.Equal(new[] { "Food", "Gifts", "Other" }, categoryEnum);
        var userText = request.RootElement.GetProperty("input")[0].GetProperty("content")
            .EnumerateArray().Where(part => part.GetProperty("type").GetString() == "input_text")
            .Select(part => part.GetProperty("text").GetString()).Single();
        Assert.DoesNotContain("Salary", userText);
    }

    // The cash form's currency pickers are backed by CurrencyCatalog and the API rejects anything
    // outside it, so a merely three-letter code would arrive as an unselectable, unsaveable value.
    [Fact]
    public async Task ProcessAsync_InvestmentScanDropsCurrencyCodesOutsideTheCatalog()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var accountId = Guid.NewGuid();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.InvestmentAccounts.Add(new InvestmentAccount
        {
            Id = accountId, UserId = "test-user", Name = "Moomoo MY", BaseCurrency = "MYR",
        });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "investment-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued", ScanType = "investment",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        var modelJson = $$"""
            {"type":"Conversion","accountId":"{{accountId}}","instrumentId":null,"tradeDate":"2026-01-01","units":null,"unitPrice":null,"cashAmount":500,"fees":null,"taxes":null,"currency":"USD","toCurrency":"XBT","toAmount":0.01,"confidence":0.9}
            """;
        var handler = new DelegateHandler((_, _) => Task.FromResult(SuccessResponse(modelJson)));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));

        using var result = JsonDocument.Parse(context.ReceiptScanJobs.Single().ResultJson!);
        Assert.Equal("USD", result.RootElement.GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("toCurrency").ValueKind);
    }

    [Fact]
    public async Task ProcessAsync_InvestmentScanSendsSelectableContextWithEnoughOutputBudget()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var accountId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.InvestmentAccounts.Add(new InvestmentAccount
        {
            Id = accountId, UserId = "test-user", Name = "Moomoo MY", BaseCurrency = "MYR",
        });
        context.InvestmentInstruments.Add(new InvestmentInstrument
        {
            Id = instrumentId, UserId = "test-user", Symbol = "VOO", Name = "Vanguard S&P 500 ETF",
            Type = "ETF", Currency = "USD", Exchange = "NASDAQ",
        });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "investment-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued", ScanType = "investment",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        string? requestJson = null;
        var modelJson = $$"""
            {"type":"Buy","accountId":"{{accountId}}","instrumentId":"{{instrumentId}}","tradeDate":"2026-01-01","units":2,"unitPrice":100,"cashAmount":200,"fees":1.25,"taxes":0.75,"currency":"USD","toCurrency":null,"toAmount":null,"confidence":0.9}
            """;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            requestJson = await request.Content!.ReadAsStringAsync(cancellationToken);
            return SuccessResponse(modelJson);
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));

        using var request = JsonDocument.Parse(requestJson!);
        Assert.True(request.RootElement.GetProperty("max_output_tokens").GetInt32() >= 800);
        var userText = request.RootElement.GetProperty("input")[0].GetProperty("content")
            .EnumerateArray().Where(part => part.GetProperty("type").GetString() == "input_text")
            .Select(part => part.GetProperty("text").GetString()).Single();
        const string prefix = "Available options JSON: ";
        Assert.StartsWith(prefix, userText);
        using var options = JsonDocument.Parse(userText![prefix.Length..]);
        var account = Assert.Single(options.RootElement.GetProperty("accounts").EnumerateArray());
        Assert.Equal(accountId, account.GetProperty("id").GetGuid());
        Assert.Equal("Moomoo MY", account.GetProperty("name").GetString());
        var instrument = Assert.Single(options.RootElement.GetProperty("instruments").EnumerateArray());
        Assert.Equal(instrumentId, instrument.GetProperty("id").GetGuid());
        Assert.Equal("VOO", instrument.GetProperty("symbol").GetString());
        Assert.Equal("Vanguard S&P 500 ETF", instrument.GetProperty("name").GetString());
    }

    // The fund is not saved yet, the total was printed where the gross was expected, and a second
    // order sits below the first. None of that may be guessed at or hidden from the reviewer.
    [Fact]
    public async Task ProcessAsync_InvestmentScanReportsWhatTheReviewerHasToSettle()
    {
        var result = await ScanInvestmentAsync("""
            {"type":"Buy","accountId":null,"instrumentId":null,"tradeDate":"2026-01-02","units":10,"unitPrice":25.5,"cashAmount":258,"netAmount":null,"fees":null,"taxes":null,"currency":"USD","toCurrency":null,"toAmount":null,"symbol":"VT","instrumentName":"Vanguard Total World","accountName":"IBKR","dateUnclear":true,"activityCount":2,"confidence":0.9}
            """);

        Assert.Equal(JsonValueKind.Null, result.GetProperty("instrumentId").ValueKind);
        Assert.Equal("VT", result.GetProperty("symbol").GetString());
        Assert.Equal("Vanguard Total World", result.GetProperty("instrumentName").GetString());
        Assert.Equal("IBKR", result.GetProperty("accountName").GetString());
        Assert.Equal(255m, result.GetProperty("cashAmount").GetDecimal());
        Assert.Equal(3m, result.GetProperty("fees").GetDecimal());
        Assert.Equal(2, result.GetProperty("activityCount").GetInt32());
        Assert.Equal(["feesWorkedOut", "dateUnclear", "severalActivities"],
            result.GetProperty("checks").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task ProcessAsync_InvestmentScanMatchesThePrintedSymbolAndNoticesAnotherCurrency()
    {
        var result = await ScanInvestmentAsync("""
            {"type":"Buy","accountId":null,"instrumentId":null,"tradeDate":"2026-01-02","units":1,"unitPrice":2000,"cashAmount":2000,"netAmount":2000,"fees":0,"taxes":0,"currency":"MYR","toCurrency":null,"toAmount":null,"symbol":"VOO.US","instrumentName":null,"accountName":null,"dateUnclear":false,"activityCount":1,"confidence":0.9}
            """);

        Assert.NotEqual(JsonValueKind.Null, result.GetProperty("instrumentId").ValueKind);
        Assert.Equal(["currencyDiffers"], result.GetProperty("checks").EnumerateArray().Select(value => value.GetString()));
    }

    // 1e40 is a valid JSON number no amount can hold. It used to surface as an unexpected error.
    [Fact]
    public async Task ProcessAsync_InvestmentScanTreatsAnImpossibleNumberAsUnread()
    {
        var result = await ScanInvestmentAsync("""
            {"type":"Dividend","accountId":null,"instrumentId":null,"tradeDate":"2026-01-02","units":1e40,"unitPrice":null,"cashAmount":12.5,"netAmount":null,"fees":null,"taxes":null,"currency":"USD","toCurrency":null,"toAmount":null,"symbol":"VOO","instrumentName":null,"accountName":null,"dateUnclear":false,"activityCount":1,"confidence":0.9}
            """);

        Assert.Equal(JsonValueKind.Null, result.GetProperty("units").ValueKind);
        Assert.Equal(12.5m, result.GetProperty("cashAmount").GetDecimal());
    }

    [Fact]
    public async Task ProcessAsync_AnUnreadableInvestmentImageIsNotCalledAReceipt()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await RunInvestmentScanAsync(context, "not json");
        var job = context.ReceiptScanJobs.Single();
        Assert.Equal("failed", job.Status);
        Assert.DoesNotContain("receipt", job.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonElement> ScanInvestmentAsync(string modelJson)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        await RunInvestmentScanAsync(context, modelJson);
        var job = context.ReceiptScanJobs.Single();
        Assert.True(job.Status == "completed", job.ErrorMessage);
        return JsonDocument.Parse(job.ResultJson!).RootElement.Clone();
    }

    private static async Task RunInvestmentScanAsync(AppDbContext context, string modelJson)
    {
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.InvestmentAccounts.Add(new InvestmentAccount { UserId = "test-user", Name = "Moomoo MY", BaseCurrency = "MYR" });
        context.InvestmentInstruments.Add(new InvestmentInstrument
        {
            UserId = "test-user", Symbol = "VOO", Name = "Vanguard S&P 500 ETF", Type = "ETF", Currency = "USD",
        });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "investment-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued", ScanType = "investment",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();
        var handler = new DelegateHandler((_, _) => Task.FromResult(SuccessResponse(modelJson)));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);
        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));
    }

    [Fact]
    public async Task ProcessAsync_WhenASplitScanIsCappedItReportsTruncationAndLostChargeScope()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.TransactionCategories.Add(new TransactionCategory { Id = "food", UserId = "test-user", Name = "Food" });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1",
            UserId = "test-user",
            Username = "alice",
            Status = "queued",
            ScanType = "receipt-split",
            StorageObjectPath = "receipts/scan-1.jpg",
            MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();

        // 90 lines is past the 80-line extraction cap, and the service charge points at a line
        // that the cap removes.
        var items = string.Join(',', Enumerable.Range(0, 90).Select(index =>
            $"{{\"name\":\"Item {index}\",\"quantity\":1,\"unitPrice\":1,\"lineTotal\":1,\"confidence\":1}}"));
        var modelJson = $$"""
            {
              "description": "Big Table",
              "date": null, "currency": "MYR", "subtotal": 90, "total": 95,
              "category": "Food", "ledgerCategory": "Essentials",
              "items": [{{items}}],
              "charges": [{"label":"Service","kind":"service","operation":"add","basis":"subtotal","amount":5,"ratePercent":null,"sequence":0,"eligibleItemIndexes":[85],"confidence":1}],
              "fieldConfidence": {"description":1,"date":0,"currency":1,"subtotal":1,"total":1},
              "truncated": false, "warnings": [], "confidence": 0.9
            }
            """;
        var handler = new DelegateHandler(_ => SuccessResponse(modelJson));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));

        var job = context.ReceiptScanJobs.Single();
        Assert.Equal("completed", job.Status);
        using var result = JsonDocument.Parse(job.ResultJson!);
        Assert.Equal(80, result.RootElement.GetProperty("items").GetArrayLength());
        Assert.True(result.RootElement.GetProperty("truncated").GetBoolean());
        var warnings = result.RootElement.GetProperty("warnings")
            .EnumerateArray()
            .Select(warning => warning.GetString() ?? string.Empty)
            .ToList();
        Assert.Contains(warnings, warning => warning.Contains("first 80 lines"));
        Assert.Contains(warnings, warning => warning.Contains("spread over every line"));
    }

    // A busy provider is not the photo's fault, and the phone no longer has the photo once the
    // upload is accepted: the job keeps its image and goes back in the queue for a while.
    [Fact]
    public async Task ProcessAsync_WhenTheProviderIsBusyKeepsTheImageAndRequeues()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.TransactionCategories.Add(new TransactionCategory { Id = "food", UserId = "test-user", Name = "Food" });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued",
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg", CreatedAt = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();
        var handler = new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.InProgress, await processor.ProcessAsync("scan-1"));

        var job = context.ReceiptScanJobs.Single();
        Assert.Equal("queued", job.Status);
        Assert.Single(imageStore.Objects);
    }

    // A misread year or a reference number read as the total used to fill the form as it was.
    [Fact]
    public async Task ProcessAsync_ReceiptScanDropsAFutureDateAndAnAmountNoColumnHolds()
    {
        var result = await ScanAsync("receipt", """
            {"description":"Lunch","amount":123456789012345,"date":"2099-01-01","category":"Food","ledgerCategory":"Essentials","confidence":0.9}
            """);

        Assert.Equal("Lunch", result.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("amount").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("date").ValueKind);
    }

    [Fact]
    public async Task ProcessAsync_SplitScanKeepsOnlyFiguresAReceiptCanHold()
    {
        var result = await ScanAsync("receipt-split", """
            {
              "description": "Dinner", "date": "2099-01-01", "currency": "MYR", "subtotal": 20, "total": 99999999999999,
              "category": "Food", "ledgerCategory": "Essentials",
              "items": [{"name":"Plates","quantity":5000,"unitPrice":2,"lineTotal":null,"confidence":0.9}],
              "charges": [{"label":"Tax","kind":"tax","operation":"add","basis":"subtotal","amount":null,"ratePercent":600,"sequence":0,"eligibleItemIndexes":[],"confidence":0.9}],
              "fieldConfidence": {"description":1,"date":1,"currency":1,"subtotal":1,"total":1},
              "truncated": false, "warnings": [], "confidence": 0.9
            }
            """);

        Assert.Equal(JsonValueKind.Null, result.GetProperty("date").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("total").ValueKind);
        Assert.Equal(999m, result.GetProperty("items")[0].GetProperty("quantity").GetDecimal());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("charges")[0].GetProperty("ratePercent").ValueKind);
    }

    // The ledger records ringgit: a foreign total must reach the form marked as foreign, and "RM"
    // must not read as a foreign code.
    [Theory]
    [InlineData("\"SGD\"", "SGD")]
    [InlineData("\"rm\"", "MYR")]
    [InlineData("\"S$\"", "SGD")]
    [InlineData("\"$\"", null)]
    [InlineData("\"XYZ\"", null)]
    [InlineData("null", null)]
    public async Task ProcessAsync_ReceiptScanReportsTheCurrencyTheTotalIsPrintedIn(string modelCurrency, string? expected)
    {
        var result = await ScanAsync("receipt", $$"""
            {"description":"Lunch","amount":12.5,"currency":{{modelCurrency}},"date":null,"category":"Food","ledgerCategory":"Essentials","confidence":0.9}
            """);

        Assert.Equal(expected, result.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task ProcessAsync_SplitScanReadsRmAsRinggit()
    {
        var result = await ScanAsync("receipt-split", """
            {
              "description": "Dinner", "date": null, "currency": "RM", "subtotal": 10, "total": 10,
              "category": "Food", "ledgerCategory": "Essentials",
              "items": [{"name":"Rice","quantity":1,"unitPrice":10,"lineTotal":10,"confidence":0.9}],
              "charges": [],
              "fieldConfidence": {"description":1,"date":1,"currency":1,"subtotal":1,"total":1},
              "truncated": false, "warnings": [], "confidence": 0.9
            }
            """);

        Assert.Equal("MYR", result.GetProperty("currency").GetString());
    }

    private static async Task<JsonElement> ScanAsync(string scanType, string modelJson)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.AppUsers.Add(new AppUser { Id = "test-user", Username = "alice", PasswordHash = "hash" });
        context.TransactionCategories.Add(new TransactionCategory { Id = "food", UserId = "test-user", Name = "Food" });
        var imageStore = new FakeReceiptImageStore();
        imageStore.Objects.Add("receipts/scan-1.jpg", "receipt-image"u8.ToArray());
        context.ReceiptScanJobs.Add(new ReceiptScanJob
        {
            Id = "scan-1", UserId = "test-user", Username = "alice", Status = "queued", ScanType = scanType,
            StorageObjectPath = "receipts/scan-1.jpg", MimeType = "image/jpeg",
        });
        await context.SaveChangesAsync();
        var handler = new DelegateHandler(_ => SuccessResponse(modelJson));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var processor = new ReceiptScanProcessor(
            new AiClient(
                new HttpClient(handler),
                TestHelpers.NewConfiguration(("OpenAiApiKey", "key"), ("OpenAiModel", "test-model")),
                NullLogger<AiClient>.Instance),
            context,
            imageStore,
            new TransactionCategoryService(context, cache),
            NullLogger<ReceiptScanProcessor>.Instance);

        Assert.Equal(ReceiptScanProcessStatus.Processed, await processor.ProcessAsync("scan-1"));
        var job = context.ReceiptScanJobs.Single();
        Assert.True(job.Status == "completed", job.ErrorMessage);
        return JsonDocument.Parse(job.ResultJson!).RootElement.Clone();
    }

    private static HttpResponseMessage SuccessResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$"""
            {
              "status": "completed",
              "output": [{ "type": "message", "content": [{ "type": "output_text", "text": {{JsonSerializer.Serialize(text)}} }] }]
            }
            """,
            Encoding.UTF8,
            "application/json"),
    };

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this((request, _) => Task.FromResult(handler(request)))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
