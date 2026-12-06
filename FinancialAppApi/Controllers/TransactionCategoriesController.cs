using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using FinancialAppApi.Models;
using FinancialAppApi.Filters;
using FinancialAppApi.Services;
using FinancialAppApi.Database;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/categories")]
[AuthorizeToken]
[RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Categories, RefreshSliceNames.Recurring)]
public class TransactionCategoriesController : ControllerBase
{
    private readonly TransactionCategoryService _categoryService;
    private readonly CategorySuggestionService _categorySuggestionService;
    private readonly ILogger<TransactionCategoriesController> _logger;

    public TransactionCategoriesController(
        TransactionCategoryService categoryService,
        CategorySuggestionService categorySuggestionService,
        ILogger<TransactionCategoriesController> logger)
    {
        _categoryService = categoryService;
        _categorySuggestionService = categorySuggestionService;
        _logger = logger;
    }

    // GET: api/categories
    [HttpGet]
    [AllowPersonalApiToken]
    public async Task<ActionResult<IEnumerable<object>>> GetCategories()
    {
        var categories = await _categoryService.GetCategoriesAsync(HttpContext.RequestAborted);
        return Ok(categories.Select(ToResponse).ToList());
    }

    [HttpGet("usage")]
    public async Task<ActionResult<IReadOnlyList<TransactionCategoryUsage>>> GetUsage(
        [FromQuery] string? startDate,
        [FromQuery] string? endDate,
        CancellationToken cancellationToken)
    {
        if (!TransactionDate.TryParseInputDate(startDate, out var start)
            || !TransactionDate.TryParseInputDate(endDate, out var end)
            || start > end)
        {
            return BadRequest(new { message = "Start date and end date must be valid dates in chronological order." });
        }

        return Ok(await _categoryService.GetUsageAsync(start, end, cancellationToken));
    }

    // POST: api/categories
    [HttpPost]
    [RefreshSlices(RefreshSliceNames.Categories)]
    public async Task<ActionResult<TransactionCategory>> PostCategory(TransactionCategoryMutationDto dto)
    {
        decimal? limit = null;
        if (!string.IsNullOrWhiteSpace(dto.CycleLimit))
        {
            try
            {
                limit = ObfuscationHelper.Deobfuscate(dto.CycleLimit);
            }
            catch (FormatException)
            {
                return BadRequest(new { message = "Cycle spending guide is invalid." });
            }
        }

        var category = new TransactionCategory { Id = dto.Id, Name = dto.Name, Type = CategoryFlowType.Normalize(dto.Type), CycleLimit = limit };
        var result = await _categoryService.CreateCategoryAsync(category);
        if (result.Status == CreateTransactionCategoryStatus.Existing)
        {
            // Idempotent replay of an already-committed create — return the stored row as success.
            return Ok(ToResponse(result.Category!));
        }
        if (result.Status != CreateTransactionCategoryStatus.Created)
        {
            return BadRequest(new { message = result.Message });
        }

        return CreatedAtAction(nameof(GetCategories), new { id = result.Category!.Id }, ToResponse(result.Category));
    }

    // PUT: api/categories/{id}
    [HttpPut("{id}")]
    [RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Categories)]
    public async Task<IActionResult> UpdateCategory(string id, UpdateCategoryDto dto)
    {
        decimal? limit = null;
        bool updateLimit = dto.CycleLimitSpecified;
        if (!string.IsNullOrWhiteSpace(dto.CycleLimit))
        {
            try
            {
                limit = ObfuscationHelper.Deobfuscate(dto.CycleLimit);
            }
            catch (FormatException)
            {
                return BadRequest(new { message = "Cycle spending guide is invalid." });
            }
        }

        var result = await _categoryService.UpdateCategoryAsync(id, dto.Type, limit, updateLimit);
        if (result.Status == UpdateCategoryCycleLimitStatus.NotFound) return NotFound();
        if (result.Status == UpdateCategoryCycleLimitStatus.InvalidAmount)
            return BadRequest(new { message = result.Message });
        if (result.Status == UpdateCategoryCycleLimitStatus.ReservedName)
            return BadRequest(new { message = result.Message });

        return Ok(ToResponse(result.Category!));
    }

    // PUT: api/categories/{id}/cycle-limit
    [HttpPut("{id}/cycle-limit")]
    [RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Categories)]
    public async Task<IActionResult> UpdateCycleLimit(string id, UpdateCategoryCycleLimitDto dto)
    {
        decimal? limit = null;
        if (!string.IsNullOrWhiteSpace(dto.CycleLimit))
        {
            try
            {
                limit = ObfuscationHelper.Deobfuscate(dto.CycleLimit);
            }
            catch (FormatException)
            {
                return BadRequest(new { message = "Cycle spending guide is invalid." });
            }
        }

        var result = await _categoryService.UpdateCategoryAsync(id, type: null, limit, updateLimit: true);
        if (result.Status == UpdateCategoryCycleLimitStatus.NotFound) return NotFound();
        if (result.Status == UpdateCategoryCycleLimitStatus.InvalidAmount)
            return BadRequest(new { message = result.Message });
        if (result.Status == UpdateCategoryCycleLimitStatus.ReservedName)
            return BadRequest(new { message = result.Message });

        return Ok(ToResponse(result.Category!));
    }

    [EnableRateLimiting("ai-assist")]
    [HttpPost("suggest")]
    [NoFinancialRefresh]
    public async Task<IActionResult> SuggestCategories(CategorySuggestionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Description))
        {
            return BadRequest(new { message = "Description is required." });
        }
        if (request.Description.Length > 300 || request.Categories?.Count > 50 ||
            request.Categories?.Any(category => string.IsNullOrWhiteSpace(category) || category.Length > 60) == true)
        {
            return BadRequest(new { message = "Suggestion input is too long." });
        }

        try
        {
            var result = await _categorySuggestionService.SuggestAsync(
                request.Description.Trim(),
                request.TxType,
                request.Categories,
                cancellationToken);
            return result.Status == AiOperationStatus.Ok
                ? Ok(new { suggestions = result.Data })
                : StatusCode(503, new { message = result.Message });
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Category suggestion request timed out.");
            return StatusCode(503, new { message = "AI service timed out. Please try again." });
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Category suggestion response was invalid JSON.");
            return StatusCode(503, new { message = "AI service returned an unreadable response. Please try again." });
        }
    }

    [EnableRateLimiting("ai-assist")]
    [HttpPost("suggest-notes")]
    [NoFinancialRefresh]
    public async Task<IActionResult> SuggestNotes(TransactionNoteSuggestionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Description))
        {
            return BadRequest(new { message = "Description is required." });
        }
        // Only guard against genuinely abusive payloads here. Individual history
        // entries (blank, overly long, or more than the model needs) are normalized
        // by SuggestNotesAsync itself, so rejecting on them would needlessly fail a
        // valid request -- e.g. a user with more than 10 past transactions.
        if (request.Description.Length > 300 || request.Category?.Length > 100 ||
            request.LedgerCategory?.Length > 50 || request.TxType?.Length > 20 ||
            request.HistoryDescriptions?.Count > 200)
        {
            return BadRequest(new { message = "Suggestion input is too long." });
        }

        try
        {
            var result = await _categorySuggestionService.SuggestNotesAsync(
                request.Description.Trim(),
                request.Category,
                request.LedgerCategory,
                request.TxType,
                request.HistoryDescriptions,
                cancellationToken);
            return result.Status == AiOperationStatus.Ok
                ? Ok(new { suggestions = result.Data })
                : StatusCode(503, new { message = result.Message });
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Transaction note suggestion request timed out.");
            return StatusCode(503, new { message = "AI service timed out. Please try again." });
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Transaction note suggestion response was invalid JSON.");
            return StatusCode(503, new { message = "AI service returned an unreadable response. Please try again." });
        }
    }

    [EnableRateLimiting("ai-assist")]
    [HttpPost("cleanup/review")]
    [NoFinancialRefresh]
    public async Task<IActionResult> ReviewCleanup(CancellationToken cancellationToken)
    {
        try
        {
            var result = await _categorySuggestionService.ReviewCategoryCleanupAsync(cancellationToken);
            return result.Status == AiOperationStatus.Ok
                ? Ok(result.Data)
                : StatusCode(503, new { message = result.Message });
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Category cleanup review request timed out.");
            return StatusCode(503, new { message = "AI service timed out. Please try again." });
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Category cleanup review response was invalid JSON.");
            return StatusCode(503, new { message = "AI service returned an unreadable response. Please try again." });
        }
    }

    // Deliberately not rate-limited with the AI review above: applying is a plain database
    // mutation that the offline outbox may replay, and it spends no provider quota.
    [HttpPost("cleanup/apply")]
    public async Task<IActionResult> ApplyCleanup(CategoryCleanupApplyRequest request)
    {
        try
        {
            var outcome = await _categorySuggestionService.ApplyCategoryCleanupAsync(request.Actions ?? []);
            return outcome.ConflictMessage != null
                ? Conflict(new { message = outcome.ConflictMessage })
                : Ok(outcome.Result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Category cleanup apply failed.");
            return StatusCode(503, new { message = "Could not apply category cleanup. Please try again." });
        }
    }

    // DELETE: api/categories/{id}
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteCategory(string id, [FromQuery] string? replacementCategoryId = null)
    {
        var result = await _categoryService.DeleteCategoryAsync(id, replacementCategoryId);
        if (result.Status == DeleteTransactionCategoryStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status == DeleteTransactionCategoryStatus.ReservedName)
        {
            return BadRequest(new { message = result.Message });
        }
        if (result.Status == DeleteTransactionCategoryStatus.InUse)
        {
            return Conflict(new
            {
                message = result.Message,
                transactionCount = result.TransactionCount,
                recurringPaymentCount = result.RecurringPaymentCount
            });
        }
        if (result.Status == DeleteTransactionCategoryStatus.InvalidReplacement)
        {
            return BadRequest(new
            {
                message = result.Message,
                transactionCount = result.TransactionCount,
                recurringPaymentCount = result.RecurringPaymentCount
            });
        }

        return NoContent();
    }

    public sealed record CategorySuggestionRequest(
        string Description,
        string? TxType,
        IReadOnlyList<string>? Categories);

    public sealed record TransactionNoteSuggestionRequest(
        string Description,
        string? Category,
        string? LedgerCategory,
        string? TxType,
        IReadOnlyList<string>? HistoryDescriptions);

    public sealed record CategoryCleanupApplyRequest(IReadOnlyList<CategoryCleanupAction>? Actions);

    internal static object ToResponse(TransactionCategory category) => new
    {
        category.Id,
        category.Name,
        Type = CategoryFlowType.Normalize(category.Type),
        CycleLimit = category.CycleLimit.HasValue
            ? ObfuscationHelper.Obfuscate(category.CycleLimit.Value)
            : null
    };

}

public class TransactionCategoryMutationDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Type { get; set; }
    // Obfuscated like every other amount. Undo of a deletion sends the old limit back.
    public string? CycleLimit { get; set; }
}

public class UpdateCategoryDto
{
    public string? Type { get; set; }

    private string? _cycleLimit;
    public string? CycleLimit
    {
        get => _cycleLimit;
        set
        {
            _cycleLimit = value;
            CycleLimitSpecified = true;
        }
    }

    [JsonIgnore]
    public bool CycleLimitSpecified { get; private set; }
}

public class UpdateCategoryCycleLimitDto
{
    public string? CycleLimit { get; set; }
}
