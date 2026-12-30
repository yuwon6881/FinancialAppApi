using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Filters;
using FinancialAppApi.Models;
using FinancialAppApi.Services.SavingsGoals;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/savings-goals")]
[AuthorizeToken]
[RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.SavingsGoals)]
public partial class SavingsGoalsController : ControllerBase
{
    private readonly SavingsGoalService _savingsGoalService;

    public SavingsGoalsController(SavingsGoalService savingsGoalService)
    {
        _savingsGoalService = savingsGoalService;
    }

    // GET: api/savings-goals
    [HttpGet]
    [AllowPersonalApiToken]
    public async Task<ActionResult<IEnumerable<SavingsGoalDto>>> GetGoals()
    {
        var goals = await _savingsGoalService.GetGoalsAsync(HttpContext.RequestAborted);
        return Ok(goals.Select(MapToDto).ToList());
    }

    // GET: api/savings-goals/pool
    // The one-balance view: what the selected bucket holds, what goals have claimed, what is free.
    // Without a bucket it describes Rewards, the pool wishlist claims are paid from.
    [HttpGet("pool")]
    [AllowPersonalApiToken]
    public async Task<IActionResult> GetPool([FromQuery] string? bucket = null)
    {
        var fundingBucket = string.IsNullOrWhiteSpace(bucket)
            ? SavingsGoalFundingBucket.Rewards
            : bucket;
        // Reading what a bucket holds and what is set aside in it works for every bucket.
        if (!SavingsGoalService.IsKnownFundingBucket(fundingBucket))
            return BadRequest(new { message = "Choose a valid bucket: Essentials, Growth, Stability, or Rewards." });
        var summary = await _savingsGoalService.GetPoolSummaryAsync(fundingBucket, HttpContext.RequestAborted);
        return Ok(MapToDto(summary));
    }

    // POST: api/savings-goals
    [HttpPost]
    [RefreshSlices(RefreshSliceNames.SavingsGoals)]
    public async Task<ActionResult<SavingsGoalDto>> PostGoal(SavingsGoalMutationDto dto)
    {
        var goal = ToGoal(dto);
        // A new commitment's number is the database's to give. One sent along could belong to another row.
        goal.Id = 0;
        var result = await _savingsGoalService.CreateGoalAsync(goal, HttpContext.RequestAborted);
        return result.Status switch
        {
            SavingsGoalMutationStatus.Success => CreatedAtAction(nameof(GetGoals), new { id = result.Goal!.Id }, MapToDto(result.Goal)),
            _ => BadRequest(new { message = result.Message })
        };
    }

    // PUT: api/savings-goals/{id}
    [HttpPut("{id}")]
    [RefreshSlices(RefreshSliceNames.SavingsGoals)]
    public async Task<IActionResult> PutGoal(int id, UpdateSavingsGoalDto dto)
    {
        var result = await _savingsGoalService.UpdateGoalAsync(
            id,
            ToGoal(dto),
            HttpContext.RequestAborted,
            dto.Seen is null ? null : ToGoal(dto.Seen));
        return result.Status switch
        {
            SavingsGoalMutationStatus.NotFound => NotFound(),
            SavingsGoalMutationStatus.Success => Ok(MapToDto(result.Goal!)),
            SavingsGoalMutationStatus.Conflict => Conflict(new { message = result.Message }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    // DELETE: api/savings-goals/{id}
    // Releases the earmark; the money returns to the free-to-spend remainder.
    [HttpDelete("{id}")]
    [RefreshSlices(RefreshSliceNames.SavingsGoals)]
    public async Task<IActionResult> DeleteGoal(int id)
    {
        var result = await _savingsGoalService.DeleteGoalAsync(id, HttpContext.RequestAborted);
        return result.Status switch
        {
            SavingsGoalMutationStatus.NotFound => NotFound(),
            SavingsGoalMutationStatus.Conflict => Conflict(new
            {
                message = "This commitment changed while it was being deleted. Refresh and try again."
            }),
            // Answered with the row, so an Undo restores what was set aside here and not what the
            // device last saw.
            _ => Ok(MapToDto(result.Goal!))
        };
    }

    // POST: api/savings-goals/restore
    // Authoritative Undo for a synced delete; preserves lifecycle fields that ordinary creation
    // deliberately resets and revalidates the earmark against today's shared pool.
    [HttpPost("restore")]
    [RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.SavingsGoals)]
    public async Task<ActionResult<SavingsGoalDto>> RestoreGoal(SavingsGoalRestoreDto dto)
    {
        var goal = ToGoal(dto);
        goal.Id = 0;
        goal.CycleFundedKey = dto.CycleFundedKey;
        goal.CycleFundedAmount = Math.Round(ReadWireAmount(dto.CycleFundedAmount), 2, MidpointRounding.AwayFromZero);
        var result = await _savingsGoalService.RestoreDeletedGoalAsync(goal, HttpContext.RequestAborted);
        return result.Status switch
        {
            SavingsGoalMutationStatus.Success => Ok(MapToDto(result.Goal!)),
            SavingsGoalMutationStatus.Conflict => Conflict(new { message = result.Message }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    // POST: api/savings-goals/{id}/contribute
    // Manual top-up (positive amount) or release (negative amount).
    [HttpPost("{id}/contribute")]
    public async Task<IActionResult> Contribute(int id, [FromBody] SavingsGoalContributionDto dto)
    {
        var amount = Math.Round(ReadWireAmount(dto.Amount), 2, MidpointRounding.AwayFromZero);
        var result = await _savingsGoalService.ContributeAsync(
            id,
            amount,
            HttpContext.RequestAborted,
            ReadOptionalWireAmount(dto.ExpectedEarmarkedAmount),
            ReadOptionalWireAmount(dto.CycleFundingChange));
        return result.Status switch
        {
            SavingsGoalMutationStatus.NotFound => NotFound(),
            SavingsGoalMutationStatus.Success => Ok(MapToContributionDto(result)),
            SavingsGoalMutationStatus.Conflict => Conflict(new { message = result.Message }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    // POST: api/savings-goals/fund
    // Distributes the named bucket's unassigned money across its goals at their deadline-derived pace.
    // Idempotent within a cycle.
    [HttpPost("fund")]
    public async Task<IActionResult> FundCurrentCycle([FromBody] SavingsGoalFundingRequestDto? dto)
    {
        var result = await _savingsGoalService.FundCurrentCycleAsync(dto?.FundingBucket, HttpContext.RequestAborted);
        if (result.Status == SavingsGoalMutationStatus.Conflict)
        {
            return Conflict(new { message = result.Message });
        }
        if (result.Status == SavingsGoalMutationStatus.FundingBucketInvalid)
        {
            return BadRequest(new { message = result.Message });
        }
        return Ok(new
        {
            goals = result.Goals.Select(MapToDto).ToList(),
            totalGranted = ObfuscationHelper.Obfuscate(result.TotalGranted),
            freeToSpend = ObfuscationHelper.Obfuscate(result.FreeToSpend),
            actionId = result.ActionId
        });
    }

    [HttpPost("fund/{actionId}/undo")]
    public async Task<IActionResult> UndoCycleFunding(string actionId)
    {
        var result = await _savingsGoalService.UndoCycleFundingAsync(actionId, HttpContext.RequestAborted);
        return result.Status switch
        {
            SavingsGoalMutationStatus.NotFound => NotFound(new { message = result.Message }),
            SavingsGoalMutationStatus.Conflict => Conflict(new { message = result.Message }),
            _ => Ok(new
            {
                goals = result.Goals.Select(MapToDto).ToList(),
                actionId = result.ActionId
            })
        };
    }

    // POST: api/savings-goals/{id}/complete
    [HttpPost("{id}/complete")]
    public async Task<IActionResult> CompleteGoal(int id, [FromBody] SavingsGoalCompletionRequestDto dto)
    {
        var result = await _savingsGoalService.CompleteGoalAsync(
            id,
            dto.AccountId,
            dto.TransactionId,
            dto.PostedAt,
            HttpContext.RequestAborted);
        return result.Status switch
        {
            SavingsGoalMutationStatus.NotFound => NotFound(),
            SavingsGoalMutationStatus.Success => Ok(new
            {
                goal = MapToDto(result.Goal!),
                transaction = TransactionsController.MapToDto(result.CompletionTransaction!)
            }),
            SavingsGoalMutationStatus.Conflict => Conflict(new { message = result.Message }),
            SavingsGoalMutationStatus.InvalidAccount => BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    private static SavingsGoal ToGoal(SavingsGoalMutationDto dto)
    {
        return new SavingsGoal
        {
            Id = dto.Id,
            Name = dto.Name?.Trim() ?? string.Empty,
            TargetAmount = Math.Round(ReadWireAmount(dto.TargetAmount), 2, MidpointRounding.AwayFromZero),
            EarmarkedAmount = Math.Round(ReadWireAmount(dto.EarmarkedAmount), 2, MidpointRounding.AwayFromZero),
            TargetDate = ResolveTargetDate(dto.TargetDate),
            Priority = dto.Priority,
            IsRecurring = dto.IsRecurring,
            RecurrenceMonths = dto.RecurrenceMonths,
            RecurrenceDayOfMonth = dto.RecurrenceDayOfMonth,
            FundingBucket = dto.FundingBucket?.Trim() ?? string.Empty,
            CreatedAt = dto.CreatedAt == default ? DateTime.UtcNow : dto.CreatedAt,
            ClientKey = dto.ClientKey
        };
    }

    // The client sends 'YYYY-MM-DD'. Route it through the same parser the ledger uses so a goal
    // deadline and a transaction date cannot disagree about what day a string means.
    private static DateTime ResolveTargetDate(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && TransactionDate.TryParseInputDate(value, out var parsed))
        {
            return TransactionDate.FromInputDate(parsed);
        }
        return default;
    }

    internal static SavingsGoalDto MapToDto(SavingsGoal goal) => FillDto(new SavingsGoalDto(), goal);

    private static T FillDto<T>(T dto, SavingsGoal goal) where T : SavingsGoalDto
    {
        dto.Id = goal.Id;
        dto.Name = goal.Name;
        dto.TargetAmount = ObfuscationHelper.Obfuscate(goal.TargetAmount);
        dto.EarmarkedAmount = ObfuscationHelper.Obfuscate(goal.EarmarkedAmount);
        dto.TargetDate = goal.TargetDate;
        dto.Priority = goal.Priority;
        dto.Status = goal.Status;
        dto.IsRecurring = goal.IsRecurring;
        dto.RecurrenceMonths = goal.RecurrenceMonths;
        dto.RecurrenceDayOfMonth = goal.RecurrenceDayOfMonth;
        dto.FundingBucket = goal.FundingBucket;
        dto.CycleFundedKey = goal.CycleFundedKey;
        dto.CycleFundedAmount = ObfuscationHelper.Obfuscate(goal.CycleFundedAmount);
        dto.CreatedAt = goal.CreatedAt;
        dto.CompletedAt = goal.CompletedAt;
        if (goal.CompletedAmount.HasValue)
            dto.CompletedAmount = ObfuscationHelper.Obfuscate(goal.CompletedAmount.Value);
        return dto;
    }

    // Undo and the success message reverse the earmark change the server applied after clamping,
    // which can be smaller than the amount the user asked to move.
    private static SavingsGoalContributionResultDto MapToContributionDto(SavingsGoalResult result) =>
        FillDto(new SavingsGoalContributionResultDto
        {
            AppliedAmount = ObfuscationHelper.Obfuscate(result.AppliedAmount ?? 0m),
            AppliedCycleFunding = ObfuscationHelper.Obfuscate(result.AppliedCycleFunding ?? 0m),
        }, result.Goal!);

    internal static SavingsGoalPoolDto MapToDto(SavingsGoalPoolSummary summary)
    {
        return new SavingsGoalPoolDto
        {
            FundingBucket = summary.FundingBucket,
            Balance = ObfuscationHelper.Obfuscate(summary.Balance),
            TotalEarmarked = ObfuscationHelper.Obfuscate(summary.TotalEarmarked),
            Unassigned = ObfuscationHelper.Obfuscate(summary.Unassigned),
            RequiredPerCycleTotal = ObfuscationHelper.Obfuscate(summary.RequiredPerCycleTotal),
            OutstandingThisCycleTotal = ObfuscationHelper.Obfuscate(summary.OutstandingThisCycleTotal),
            CurrentCycleKey = summary.CurrentCycleKey
        };
    }

    private static decimal? ReadOptionalWireAmount(JsonElement amount) =>
        amount.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : Math.Round(ReadWireAmount(amount), 2, MidpointRounding.AwayFromZero);

    private static decimal ReadWireAmount(JsonElement amount)
    {
        return amount.ValueKind switch
        {
            JsonValueKind.String => ObfuscationHelper.Deobfuscate(amount.GetString() ?? string.Empty),
            JsonValueKind.Number => amount.TryGetDecimal(out var value) ? value : FinancialConstants.MaxMoneyAmount + 1m,
            _ => 0m
        };
    }
}

public class SavingsGoalMutationDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public JsonElement TargetAmount { get; set; }
    public JsonElement EarmarkedAmount { get; set; }
    public string? TargetDate { get; set; }
    public string Priority { get; set; } = "Medium";
    public bool IsRecurring { get; set; }
    public int RecurrenceMonths { get; set; } = 12;
    /// <summary>The day the commitment repeats on, which a month-end deadline cannot show.</summary>
    public int? RecurrenceDayOfMonth { get; set; }
    // Required on create. An edit that names none keeps the commitment's current bucket rather
    // than quietly moving it.
    public string? FundingBucket { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? ClientKey { get; set; }
}

public sealed class UpdateSavingsGoalDto : SavingsGoalMutationDto
{
    // The commitment as the device had it when the edit was made. What the edit left as it was then
    // is no part of it, so a change made on another device meanwhile stays.
    [ValidateNever]
    public SavingsGoalMutationDto? Seen { get; set; }
}

public class SavingsGoalContributionDto
{
    public JsonElement Amount { get; set; }
    /// <summary>What the caller saw set aside. When it no longer matches, nothing moves.</summary>
    public JsonElement ExpectedEarmarkedAmount { get; set; }
    /// <summary>Undo only: how far this cycle's funding should move, when that is not the amount.</summary>
    public JsonElement CycleFundingChange { get; set; }
}

public sealed class SavingsGoalRestoreDto : SavingsGoalMutationDto
{
    public string? CycleFundedKey { get; set; }
    public JsonElement CycleFundedAmount { get; set; }
}

public class SavingsGoalCompletionRequestDto
{
    public string? AccountId { get; set; }
    public string? TransactionId { get; set; }
    public DateTime? PostedAt { get; set; }
}

public class SavingsGoalFundingRequestDto
{
    public string? FundingBucket { get; set; }
}

public class SavingsGoalDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TargetAmount { get; set; } = string.Empty;
    public string EarmarkedAmount { get; set; } = string.Empty;
    public DateTime TargetDate { get; set; }
    public string Priority { get; set; } = "Medium";
    public string Status { get; set; } = SavingsGoalStatus.Active;
    public bool IsRecurring { get; set; }
    public int RecurrenceMonths { get; set; }
    public int? RecurrenceDayOfMonth { get; set; }
    public string FundingBucket { get; set; } = string.Empty;
    public string? CycleFundedKey { get; set; }
    public string CycleFundedAmount { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CompletedAmount { get; set; }
}

public class SavingsGoalContributionResultDto : SavingsGoalDto
{
    /// <summary>The earmark change actually applied, signed; obfuscated like every amount.</summary>
    public string AppliedAmount { get; set; } = string.Empty;
    /// <summary>How far this cycle's funding moved, signed; Undo sends its opposite back.</summary>
    public string AppliedCycleFunding { get; set; } = string.Empty;
}

public class SavingsGoalPoolDto
{
    public string FundingBucket { get; set; } = string.Empty;
    public string Balance { get; set; } = string.Empty;
    public string TotalEarmarked { get; set; } = string.Empty;
    public string Unassigned { get; set; } = string.Empty;
    public string RequiredPerCycleTotal { get; set; } = string.Empty;
    public string OutstandingThisCycleTotal { get; set; } = string.Empty;
    public string CurrentCycleKey { get; set; } = string.Empty;
}
