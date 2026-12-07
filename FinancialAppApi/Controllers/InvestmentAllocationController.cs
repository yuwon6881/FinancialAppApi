using FinancialAppApi.Filters;
using FinancialAppApi.Services.Investments;
using Microsoft.AspNetCore.Mvc;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Controllers;

[ApiController]
[AuthorizeToken]
[Route("api/investments")]
[RefreshSlices(RefreshSliceNames.Investments)]
public sealed class InvestmentAllocationController(
    InvestmentPortfolioService portfolioService,
    InvestmentAllocationService allocationService) : ControllerBase
{
    [HttpGet("allocation")]
    [AllowPersonalApiToken]
    public async Task<ActionResult<InvestmentAllocationOverviewDto>> GetAllocation()
        => Ok(await portfolioService.GetAllocationAsync(HttpContext.RequestAborted));

    [HttpPut("allocation/plan")]
    public async Task<ActionResult<InvestmentPlanDto>> UpdatePlan(InvestmentPlanMutationDto dto)
    {
        var (plan, error) = await allocationService.UpdatePlanAsync(dto, HttpContext.RequestAborted);
        if (error == InvestmentAllocationService.StalePlanError) return Conflict(new { message = error });
        if (error is not null) return BadRequest(new { message = error });
        return Ok(plan);
    }

    [HttpPut("instruments/{id:guid}/allocation-sleeve")]
    public async Task<IActionResult> UpdateAllocationSleeve(Guid id, AllocationSleeveMutationDto dto)
    {
        var (found, validGroup) = await allocationService.UpdateAllocationSleeveAsync(id, dto.Sleeve, HttpContext.RequestAborted);
        if (!validGroup) return BadRequest(new { message = "Choose an existing portfolio group or leave the investment unassigned." });
        return found ? NoContent() : NotFound();
    }

    [HttpPut("allocation/order")]
    public async Task<IActionResult> UpdateAllocationOrder(AllocationOrderMutationDto dto)
    {
        if (dto.InstrumentIds.Count != dto.InstrumentIds.Distinct().Count())
            return BadRequest(new { message = "Each investment may appear only once in the classification order." });

        if (!await allocationService.UpdateAllocationOrderAsync(dto.InstrumentIds, HttpContext.RequestAborted))
            return BadRequest(new { message = "This order is out of date: it must list every current investment and nothing else. Reload and try again." });
        return NoContent();
    }
}

public sealed record AllocationOrderMutationDto(IReadOnlyList<Guid> InstrumentIds);
