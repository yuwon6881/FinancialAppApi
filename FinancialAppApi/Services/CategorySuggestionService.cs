using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using FinancialAppApi.Diagnostics;

namespace FinancialAppApi.Services;

public sealed record CategorySuggestion(string Category, double Confidence);
public sealed record TransactionNoteSuggestion(string Note, string Reason);
public sealed record CategoryCleanupSuggestion(
    string Id,
    string Type,
    string Title,
    string Summary,
    IReadOnlyList<string> Categories,
    string? TargetCategory,
    string? NewCategoryName,
    int AffectedTransactionCount,
    double Confidence,
    string? SourceFlow = null,
    string? TargetFlow = null,
    // AffectedTransactionCount is the lifetime number of entries the change moves or relabels;
    // this is how many of them fall in the recent sample the review read.
    int RecentTransactionCount = 0,
    int AffectedRecurringPaymentCount = 0,
    // Categories whose spending limit stops being tracked if the suggestion is applied.
    IReadOnlyList<string>? SpendingGuideCategories = null);

public sealed record CategoryCleanupReview(IReadOnlyList<CategoryCleanupSuggestion> Suggestions);
public sealed record CategoryCleanupAction(
    string Type,
    IReadOnlyList<string>? Categories = null,
    string? TargetCategory = null,
    string? NewCategoryName = null,
    IReadOnlyList<string>? TransactionIds = null,
    IReadOnlyList<string>? RecurringPaymentIds = null,
    string? CategoryId = null,
    string? CategoryType = null,
    decimal? CycleLimit = null,
    // restoreGuides only: past-cycle limits as they were before a merge restated them.
    string? CycleKey = null,
    IReadOnlyList<CategoryGuideSnapshot>? Guides = null);

public sealed record CategoryCleanupApplyResult(int AppliedCount, IReadOnlyList<CategoryCleanupAction> UndoActions);

// Same Status-plus-message idea as CategoryCleanupApplyResult's sibling below, but for the
// apply path specifically: a conflict (category now in use) aborts the whole transaction, so
// the controller needs to tell "applied" apart from "rolled back" without a thrown exception.
public sealed record CategoryCleanupApplyOutcome(CategoryCleanupApplyResult? Result, string? ConflictMessage)
{
    public static CategoryCleanupApplyOutcome Ok(CategoryCleanupApplyResult result) => new(result, null);
    public static CategoryCleanupApplyOutcome Conflict(string message) => new(null, message);
}

// Mirrors the Status-enum-plus-message pattern the rest of the app uses for expected
// failures (e.g. CreateTransactionCategoryResult/DeleteTransactionCategoryResult) instead
// of exceptions, so the controller can switch on a result the same way it does for every
// non-AI endpoint.
public enum AiOperationStatus { Ok, Unavailable }

public sealed record AiOperationResult<T>(AiOperationStatus Status, T? Data, string? Message = null)
{
    public static AiOperationResult<T> Ok(T data) => new(AiOperationStatus.Ok, data);
    public static AiOperationResult<T> Failed(string message) => new(AiOperationStatus.Unavailable, default, message);
}

public sealed partial class CategorySuggestionService
{
    private sealed record CategoryReviewTransaction(string Id, string Description, string Category, string LedgerCategory, decimal Amount);
    private sealed record CategoryReviewCategory(string Name, string Flow);

    // Category suggestions run at temperature 0.0 against a fixed (description, txType,
    // categories) input, so an identical call is expected to produce an identical answer --
    // caching it briefly avoids paying for a repeat AI call when a user revisits/re-blurs
    // the same description field, which is common while filling out a transaction form.
    private const string SuggestCachePrefix = "ai-category-suggest:";
    private static readonly TimeSpan SuggestCacheTtl = TimeSpan.FromMinutes(15);
    internal const int MaxCleanupActions = 100;
    internal const int MaxReviewSuggestions = 10;
    private const string CleanupCachePrefix = "ai-category-cleanup:";
    private static readonly TimeSpan CleanupCacheTtl = TimeSpan.FromMinutes(10);

    private readonly AiClient _aiClient;
    private readonly AppDbContext _context;
    private readonly TransactionCategoryService _categoryService;
    private readonly IMemoryCache _cache;
    private readonly CategoryCleanupApplier _cleanupApplier;

    public CategorySuggestionService(
        AiClient aiClient,
        AppDbContext context,
        TransactionCategoryService categoryService,
        IMemoryCache cache,
        CategoryCleanupApplier cleanupApplier)
    {
        _aiClient = aiClient;
        _context = context;
        _categoryService = categoryService;
        _cache = cache;
        _cleanupApplier = cleanupApplier;
    }

    public async Task<AiOperationResult<IReadOnlyList<CategorySuggestion>>> SuggestAsync(
        string description,
        string? txType,
        IEnumerable<string>? requestedCategories,
        CancellationToken cancellationToken = default)
    {
        // Categories are authoritative server data. The client list is retained in the API
        // shape for compatibility, but cannot expand or inject text into the model's choices.
        var safeTxType = string.Equals(txType, "inflow", StringComparison.OrdinalIgnoreCase)
            ? "inflow"
            : "outflow";
        var requested = NormalizeCategoryNames(requestedCategories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dbCategories = await _categoryService.GetCategoriesAsync(cancellationToken);
        var matchingCategories = dbCategories
            .Where(c => c.Type == CategoryFlowType.Both || c.Type == safeTxType || string.IsNullOrEmpty(c.Type))
            .ToList();
        var allCategoryNames = matchingCategories
            .Select(c => c.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name)
            .ToList();
        var requestedServerCategories = allCategoryNames.Where(requested.Contains).ToList();
        var categoryNames = requestedServerCategories.Count > 0 ? requestedServerCategories : allCategoryNames;

        var cacheKey = SuggestCachePrefix + _context.RequireCurrentUserId() + ":" + string.Join('|', [
            description.Trim().ToLowerInvariant(),
            safeTxType,
            string.Join(',', categoryNames.Select(c => c.ToLowerInvariant()))
        ]);
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<CategorySuggestion>? cached) && cached != null)
        {
            Telemetry.CacheHitsCounter.Add(1, new KeyValuePair<string, object?>("cache_type", "ai-category-suggest"));
            return AiOperationResult<IReadOnlyList<CategorySuggestion>>.Ok(cached);
        }
        Telemetry.CacheMissesCounter.Add(1, new KeyValuePair<string, object?>("cache_type", "ai-category-suggest"));

        var normalizedDescription = description.Trim().ToLowerInvariant();
        var historicalCategories = await _context.Transactions
            .AsNoTracking()
            .Where(t => t.LedgerCategory != "Discarded" && t.Description.ToLower() == normalizedDescription)
            .GroupBy(t => t.Category)
            .Select(group => new { Category = group.Key, Count = group.Count() })
            .OrderByDescending(group => group.Count)
            .Take(3)
            .ToListAsync(cancellationToken);
        var historicalSuggestions = historicalCategories
            .Select(match => categoryNames.FirstOrDefault(c => string.Equals(c, match.Category, StringComparison.OrdinalIgnoreCase)))
            .Where(category => category != null)
            .Select((category, index) => new CategorySuggestion(category!, Math.Max(0.90, 0.99 - index * 0.04)))
            .ToList();
        if (historicalSuggestions.Count > 0)
        {
            _cache.Set(cacheKey, historicalSuggestions, SuggestCacheTtl);
            return AiOperationResult<IReadOnlyList<CategorySuggestion>>.Ok(historicalSuggestions);
        }

        if (!_aiClient.IsConfigured)
        {
            return AiOperationResult<IReadOnlyList<CategorySuggestion>>.Failed("AI category suggestions are not configured.");
        }

        var categoriesJson = JsonSerializer.Serialize(categoryNames);
        var content = $@"Transaction description: {JsonSerializer.Serialize(description)}
Transaction type: {safeTxType}
Available categories JSON array: {categoriesJson}";

        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [AiPart.FromText(content)],
                new AiGenerationOptions(
                    Feature: "category-suggestion",
                    Temperature: 0,
                    // Reasoning tokens count against MaxOutputTokens, so a tight budget
                    // lets the thinking pass starve the JSON output and trip MAX_TOKENS -- which the
                    // client treats as a hard failure, silently yielding zero suggestions. Keep
                    // thinking at its minimum ("low") and leave ample room for both it and the
                    // small JSON payload. (Omitting explicit reasoning effort is worse: the model
                    // then defaults to a larger, dynamic thinking budget.)
                    MaxOutputTokens: 512,
                    SystemInstruction: SuggestSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.CategorySuggestions(categoryNames),
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:CategorySuggestion"),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return AiOperationResult<IReadOnlyList<CategorySuggestion>>.Failed(ex.Message);
        }

        var suggestions = ParseSuggestions(text, categoryNames);
        _cache.Set(cacheKey, suggestions, SuggestCacheTtl);
        return AiOperationResult<IReadOnlyList<CategorySuggestion>>.Ok(suggestions);
    }

    private const string SuggestSystemInstruction = @"Rank the best transaction categories for a personal finance app.
Rules:
- category must be copied exactly from the available categories list.
- confidence is a number from 0.0 to 1.0.
- Return at most 3 suggestions, ordered from highest confidence to lowest.
- Do not include ledger categories. Do not create new category names.";

    public async Task<AiOperationResult<IReadOnlyList<TransactionNoteSuggestion>>> SuggestNotesAsync(
        string description,
        string? category,
        string? ledgerCategory,
        string? txType,
        IEnumerable<string>? historyDescriptions,
        CancellationToken cancellationToken = default)
    {
        if (!_aiClient.IsConfigured)
        {
            return AiOperationResult<IReadOnlyList<TransactionNoteSuggestion>>.Failed("AI category suggestions are not configured.");
        }

        var history = (historyDescriptions ?? [])
            .Select(h => h.Trim())
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(h => h.Length > 150 ? h[..150] : h)
            .Take(8)
            .ToList();

        var content = $@"Current description: {JsonSerializer.Serialize(description)}
Transaction type: {JsonSerializer.Serialize(txType ?? "")}
Category: {JsonSerializer.Serialize(category ?? "")}
Ledger category: {JsonSerializer.Serialize(ledgerCategory ?? "")}
Recent description examples JSON array: {JsonSerializer.Serialize(history)}";

        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [AiPart.FromText(content)],
                new AiGenerationOptions(
                    Feature: "note-suggestion",
                    Temperature: 0.2,
                    // Same MAX_TOKENS starvation risk as category-suggestion, and notes emit more
                    // text (3 notes + reasons), so give even more headroom on top of "low" thinking.
                    MaxOutputTokens: 640,
                    SystemInstruction: SuggestNotesSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.NoteSuggestions,
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:NoteSuggestion"),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return AiOperationResult<IReadOnlyList<TransactionNoteSuggestion>>.Failed(ex.Message);
        }

        return AiOperationResult<IReadOnlyList<TransactionNoteSuggestion>>.Ok(ParseNoteSuggestions(text));
    }

    private const string SuggestNotesSystemInstruction = @"Return up to 3 concise, useful transaction-description alternatives.
Rules:
- Do not invent details like people, locations, receipt numbers, or dates.
- Preserve merchant/product words if present.
- Keep each note under 70 characters.
- Use title case only when it looks natural for a merchant or proper name.
- Offer as many distinct alternatives as the input reasonably allows (e.g. a cleaned version and a shorter version). It is fine to return only 1 or 2 when the description is already short and clean -- do not pad with near-duplicates just to reach 3.";

    public async Task<AiOperationResult<CategoryCleanupReview>> ReviewCategoryCleanupAsync(CancellationToken cancellationToken = default)
    {
        var categories = await _categoryService.GetCategoriesAsync();
        var visibleCategoryDetails = categories
            .Where(c => !TransactionCategoryService.IsReservedName(c.Name))
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => new CategoryReviewCategory(c.Name.Trim(), CategoryFlowType.Normalize(c.Type)))
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(c => c.Name)
            .ToList();
        var visibleCategories = visibleCategoryDetails.Select(category => category.Name).ToList();

        if (visibleCategories.Count == 0)
        {
            return AiOperationResult<CategoryCleanupReview>.Ok(new CategoryCleanupReview([]));
        }

        var recentTransactions = await _context.Transactions
            .AsNoTracking()
            .Where(t => t.LedgerCategory != "Discarded")
            .OrderByDescending(t => t.Date)
            .ThenByDescending(t => t.PostedAt)
            .ThenByDescending(t => t.Id)
            .Take(1000)
            .Select(t => new CategoryReviewTransaction(t.Id, t.Description, t.Category, t.LedgerCategory, t.Amount))
            .ToListAsync(cancellationToken);

        var impact = await LoadCategoryImpactAsync(categories.Where(c => !TransactionCategoryService.IsReservedName(c.Name)), cancellationToken);
        var flowByName = visibleCategoryDetails.ToDictionary(c => c.Name, c => c.Flow, StringComparer.OrdinalIgnoreCase);
        var recent = recentTransactions.Select(t => (t.Category, t.Amount)).ToList();
        var usage = visibleCategoryDetails
            .Select(category =>
            {
                var matches = recentTransactions
                    .Where(t => string.Equals(t.Category, category.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var lifetime = impact.GetValueOrDefault(category.Name, CategoryImpact.None);
                return new
                {
                    category = category.Name,
                    flow = category.Flow,
                    count = matches.Count,
                    inflowCount = matches.Count(t => t.Amount > 0),
                    outflowCount = matches.Count(t => t.Amount < 0),
                    lifetimeCount = lifetime.Transactions,
                    recurringPaymentCount = lifetime.RecurringPayments,
                    hasSpendingLimit = lifetime.HasSpendingGuide,
                    examples = matches.Take(8).Select(t => new { t.Description, txType = t.Amount < 0 ? "outflow" : "inflow" })
                        .Distinct().Take(5).ToList()
                };
            })
            .ToList();

        // Lifetime counts are part of the prompt, so they are part of the cache key: a change to an
        // old record or a bill refreshes the review instead of serving a stale recommendation.
        var content = $@"Existing categories JSON array: {JsonSerializer.Serialize(visibleCategoryDetails)}
Recent usage JSON array: {JsonSerializer.Serialize(usage)}";

        var cacheHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var cleanupCacheKey = CleanupCachePrefix + _context.RequireCurrentUserId() + ":" + cacheHash;
        if (_cache.TryGetValue(cleanupCacheKey, out CategoryCleanupReview? cachedReview) && cachedReview != null)
        {
            Telemetry.CacheHitsCounter.Add(1, new KeyValuePair<string, object?>("cache_type", "ai-category-cleanup"));
            return AiOperationResult<CategoryCleanupReview>.Ok(cachedReview);
        }
        Telemetry.CacheMissesCounter.Add(1, new KeyValuePair<string, object?>("cache_type", "ai-category-cleanup"));

        var deterministicSuggestions = usage
            // Never used anywhere, and not kept for a spending limit the user set on purpose.
            .Where(item => item.lifetimeCount == 0 && item.recurringPaymentCount == 0 && !item.hasSpendingLimit)
            .Select(item => new CategoryCleanupSuggestion(
                $"cleanup-unused-{item.category.ToLowerInvariant()}",
                "delete",
                $"Remove {item.category}",
                "Nothing has ever been filed under this category, and no bill uses it.",
                [item.category],
                null,
                null,
                0,
                1))
            .Concat(usage
                .Where(item => item.count is >= 1 and <= 3)
                .Select(item => new CategoryCleanupSuggestion(
                    $"cleanup-low-use-{item.category.ToLowerInvariant()}",
                    "consolidate",
                    $"Consolidate {item.category}",
                    $"Used {item.count} time{(item.count == 1 ? "" : "s")} recently.",
                    [item.category],
                    null,
                    null,
                    item.count,
                    0.95)))
            .Select(suggestion => WithLifetimeImpact(suggestion, impact, flowByName, recent))
            .OfType<CategoryCleanupSuggestion>()
            .Take(MaxReviewSuggestions)
            .ToList();

        if (!_aiClient.IsConfigured)
        {
            var deterministicReview = new CategoryCleanupReview(deterministicSuggestions);
            _cache.Set(cleanupCacheKey, deterministicReview, CleanupCacheTtl);
            return AiOperationResult<CategoryCleanupReview>.Ok(deterministicReview);
        }

        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [AiPart.FromText(content)],
                new AiGenerationOptions(
                    Feature: "category-cleanup",
                    Temperature: 0.1,
                    MaxOutputTokens: 700,
                    SystemInstruction: ReviewCleanupSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.CategoryCleanup,
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:CategoryCleanup"),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return AiOperationResult<CategoryCleanupReview>.Failed(ex.Message);
        }

        var aiReview = ParseCategoryCleanupReview(text, visibleCategoryDetails, recentTransactions);
        var combined = aiReview.Suggestions
            .Select(suggestion => WithLifetimeImpact(suggestion, impact, flowByName, recent))
            .OfType<CategoryCleanupSuggestion>()
            .OrderByDescending(suggestion => suggestion.Type == "changeFlow")
            .ThenByDescending(suggestion => suggestion.Confidence)
            .Concat(deterministicSuggestions)
            // An "add" carries no source categories, so keying on type+categories alone folded
            // every proposed new category into one row.
            .GroupBy(
                suggestion => $"{suggestion.Type}:{string.Join('|', suggestion.Categories)}:{suggestion.TargetCategory}:{suggestion.NewCategoryName}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            // More than the panel shows at once, so dismissing one surfaces the next instead of an
            // empty slot.
            .Take(MaxReviewSuggestions)
            .ToList();
        var review = new CategoryCleanupReview(combined);
        _cache.Set(cleanupCacheKey, review, CleanupCacheTtl);
        return AiOperationResult<CategoryCleanupReview>.Ok(review);
    }

    private const string ReviewCleanupSystemInstruction = @"Review custom transaction categories and suggest safe CATEGORY-level cleanup only.
Rules:
- Return at most 5 suggestions. An empty suggestions array is a completely valid and often correct answer when the existing categories already look healthy -- never invent a suggestion just to have something to say.
- Never suggest moving, recategorizing, or swapping an individual transaction. Every suggestion must act on a whole category, not a single entry -- that kind of change is out of scope here.
- For delete, only choose categories whose lifetimeCount and recurringPaymentCount are both zero. Never delete a category with hasSpendingLimit true; the user set that limit on purpose.
- count is recent usage only. lifetimeCount is every entry ever filed there, and is what a merge or consolidate would move.
- For merge, only propose it when the two categories are genuinely duplicative in overall purpose across most of their usage (e.g. two categories that mean the same thing, like ""Streaming"" and ""Subscriptions""). Do not propose a merge just because one transaction in a category could also fit under another category -- a single overlapping entry is never sufficient reason to fold an entire category into another one.
- For consolidate, use this instead of merge when a category has very few recent transactions (roughly 1-3) and a small lifetimeCount so it's a candidate for cleanup, but you are not confident every transaction in it belongs in one specific other category. Always leave targetCategory null for consolidate -- never guess a destination category; the app will ask the user to manually pick where those few transactions should go.
- For add, newCategoryName must not already exist and should be broadly useful.
- For changeFlow, use exactly one existing category, set sourceFlow to its current flow and targetFlow to both, inflow, or outflow. Only propose it with confidence of at least 0.8 when the category name and/or recent transaction directions strongly show that its saved flow is wrong. Use both for genuinely mixed use. Do not propose a no-op.
- Never suggest Transfer or Adjustment.
- Prefer conservative cleanup. If unsure, return fewer suggestions or none at all.";
}
