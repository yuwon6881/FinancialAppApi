using Microsoft.AspNetCore.Http.Features;
using FinancialAppApi.Services.Documents;
using Microsoft.AspNetCore.Mvc;

namespace FinancialAppApi.Controllers;

public partial class DocumentsController
{
    [HttpGet("years")]
    public async Task<IActionResult> GetAvailableTaxYears(CancellationToken ct) =>
        Ok(await _service.GetAvailableTaxYearsAsync(ct));

    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview([FromQuery] int? taxYear, CancellationToken ct)
    {
        var availableYears = await _service.GetAvailableTaxYearsAsync(ct);
        // Wider than the list: a year too old to be offered can still be the one an open screen holds.
        if (taxYear is { } requestedYear && !await _service.CanReadTaxYearAsync(requestedYear, ct))
            return BadRequest(new { message = _service.TaxYearValidationMessage });
        var selectedTaxYear = taxYear ?? _service.ResolveDefaultTaxYear(availableYears);
        var usage = await _service.GetUsageAsync(ct);
        var retention = await _retentionService.GetReviewAsync(ct);
        var (summary, reliefCategories, sharedCaps) = await _service.GetTaxYearOverviewAsync(selectedTaxYear, ct);

        return Ok(new
        {
            usage,
            availableYears,
            currentTaxYear = _service.ResolveDefaultTaxYear(availableYears),
            maxConfigurableTaxYear = _service.MaxConfigurableTaxYear,
            retention,
            selectedTaxYear = (int?)selectedTaxYear,
            summary,
            reliefCategories,
            sharedCaps,
        });
    }

    [HttpGet("constraints")]
    public IActionResult GetConstraints() => Ok(_service.GetConstraints());

    [HttpGet("relief-categories/batch")]
    public async Task<IActionResult> GetCategoryBatch([FromQuery] int[] years, CancellationToken ct)
    {
        if (years.Length is 0 or > 100) return BadRequest();
        return Ok(await _service.GetCategoryBatchAsync(years, ct));
    }

    [HttpGet("relief-categories")]
    public async Task<IActionResult> GetReliefCategories([FromQuery] int taxYear, CancellationToken ct)
    {
        if (!await _service.CanReadTaxYearAsync(taxYear, ct))
            return BadRequest(new { message = "Tax year is invalid." });

        return Ok(await _service.GetReliefCategoriesAsync(taxYear, ct));
    }

    [HttpPost("relief-categories/{taxYear:int}")]
    public async Task<IActionResult> AddReliefCategory(
        int taxYear,
        [FromBody] SaveTaxReliefCategoryRequest request,
        CancellationToken ct)
    {
        var result = await _service.AddReliefCategoryAsync(
            taxYear, request.Name, request.Limit, request.SharedCapId, ct);
        return TaxReliefCategoryResult(result);
    }

    [HttpPatch("relief-categories/{taxYear:int}/{categoryId}")]
    public async Task<IActionResult> UpdateReliefCategory(
        int taxYear,
        string categoryId,
        [FromBody] SaveTaxReliefCategoryRequest request,
        CancellationToken ct)
    {
        var result = await _service.UpdateReliefCategoryAsync(
            taxYear, categoryId, request.Name, request.Limit, ct, request.Seen);
        return TaxReliefCategoryResult(result);
    }

    [HttpDelete("relief-categories/{taxYear:int}/{categoryId}")]
    public async Task<IActionResult> DeleteReliefCategory(
        int taxYear,
        string categoryId,
        CancellationToken ct)
    {
        var result = await _service.DeleteReliefCategoryAsync(taxYear, categoryId, ct);
        return result.Status == TaxReliefCategoryMutationStatus.Saved
            ? NoContent()
            : TaxReliefCategoryResult(result);
    }

    [HttpPost("relief-shared-caps/{taxYear:int}")]
    public async Task<IActionResult> AddSharedCap(
        int taxYear,
        [FromBody] SaveTaxReliefSharedCapRequest request,
        CancellationToken ct) =>
        SharedCapResult(await _service.AddSharedCapAsync(
            taxYear, request.Id, request.Name, request.Limit, request.CategoryIds, ct));

    [HttpPatch("relief-shared-caps/{taxYear:int}/{capId}")]
    public async Task<IActionResult> UpdateSharedCap(
        int taxYear,
        string capId,
        [FromBody] SaveTaxReliefSharedCapRequest request,
        CancellationToken ct) =>
        SharedCapResult(await _service.UpdateSharedCapAsync(
            taxYear, capId, request.Name, request.Limit, request.CategoryIds, ct, request.Seen));

    [HttpDelete("relief-shared-caps/{taxYear:int}/{capId}")]
    public async Task<IActionResult> DeleteSharedCap(int taxYear, string capId, CancellationToken ct)
    {
        var result = await _service.DeleteSharedCapAsync(taxYear, capId, ct);
        return result.Status == TaxReliefCategoryMutationStatus.Saved ? NoContent() : SharedCapResult(result);
    }

    private IActionResult SharedCapResult(TaxReliefSharedCapMutationResult result) =>
        result.Status switch
        {
            TaxReliefCategoryMutationStatus.Saved => Ok(result.Cap),
            TaxReliefCategoryMutationStatus.Duplicate => Conflict(new { message = "A shared cap with this name already exists for the selected tax year." }),
            TaxReliefCategoryMutationStatus.NotFound => NotFound(),
            _ => BadRequest(new { message = "A shared cap needs a name, a limit and at least one relief of the selected tax year." }),
        };

    [HttpGet("summary/{taxYear:int}")]
    public async Task<IActionResult> GetTaxYearSummary(int taxYear, CancellationToken ct)
    {
        // An out-of-range year is a bad request, not a missing resource — the same answer
        // /relief-categories already gives for the same input.
        if (!await _service.CanReadTaxYearAsync(taxYear, ct))
            return BadRequest(new { message = _service.TaxYearValidationMessage });

        var summary = await _service.GetTaxYearSummaryAsync(taxYear, ct);
        return summary == null ? NotFound() : Ok(summary);
    }

    /// <summary>
    /// Tax years at or near the end of the period they are worth keeping. Replaces the old
    /// <c>/expired</c> route, whose name stopped being true once the payload also carried years that
    /// have not expired yet.
    /// </summary>
    [HttpGet("retention")]
    public async Task<IActionResult> GetRetentionReview(CancellationToken ct) =>
        Ok(await _retentionService.GetReviewAsync(ct));

    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] int? taxYear, CancellationToken ct)
    {
        if (!await _service.HasDocumentsForExportAsync(taxYear, ct))
            return NotFound(new { message = "There are no documents to export." });

        var suffix = taxYear?.ToString() ?? "all-tax-years";
        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = $"attachment; filename=\"tax-vault-{suffix}.zip\"";
        HttpContext.Features.Get<IHttpBodyControlFeature>()?.AllowSynchronousIO = true;
        return await StreamZipAsync(output => _service.WriteZipAsync(taxYear, output, ct));
    }
}
