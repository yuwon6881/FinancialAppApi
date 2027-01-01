using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using FinancialAppApi.Filters;
using FinancialAppApi.Services;
using FinancialAppApi.Database;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/financial")]
[AuthorizeToken]
[RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Recurring, RefreshSliceNames.Categories, RefreshSliceNames.Wishlist, RefreshSliceNames.SavingsGoals, RefreshSliceNames.Loans, RefreshSliceNames.Investments, RefreshSliceNames.Documents)]
public class FinancialController : ControllerBase
{
    private readonly FinancialService _financialService;

    public FinancialController(FinancialService financialService)
    {
        _financialService = financialService;
    }

    // GET: api/financial/wallet-balance
    [HttpGet("wallet-balance")]
    [AllowPersonalApiToken]
    public async Task<ActionResult<object>> GetWalletBalance()
    {
        return Ok(await _financialService.GetWalletBalanceAsync(HttpContext.RequestAborted));
    }

    // GET: api/financial/dashboard
    [HttpGet("dashboard")]
    [AllowPersonalApiToken]
    public async Task<ActionResult<object>> GetDashboardData(
        [FromQuery(Name = "month")] string? queryMonth = null,
        [FromQuery(Name = "year")] int? queryYear = null,
        [FromQuery(Name = "persistSelection")] bool persistSelection = true,
        [FromQuery(Name = "summaryOnly")] bool summaryOnly = false,
        [FromQuery(Name = "includeRecovery")] bool includeRecovery = false,
        [FromQuery(Name = "comparisonOnly")] bool comparisonOnly = false)
    {
        if (!IsValidPeriod(queryMonth, queryYear))
            return BadRequest(new { message = "Month must be a valid three-letter abbreviation and include a year." });
        // The recap's "since last cycle" figures. A client that talks to an older server gets the whole
        // summary instead, which holds the same fields.
        if (comparisonOnly)
            return Ok(await _financialService.GetCycleComparisonAsync(queryMonth, queryYear, HttpContext.RequestAborted));
        return Ok(await _financialService.GetDashboardDataAsync(
            queryMonth,
            queryYear,
            persistSelection && !HttpContext.Items.ContainsKey(AllowPersonalApiTokenAttribute.TokenIdKey),
            summaryOnly,
            HttpContext.RequestAborted,
            includeRecovery));
    }

    // GET: api/financial/dashboard/insights
    [HttpGet("dashboard/insights")]
    [AllowPersonalApiToken]
    public async Task<ActionResult<object>> GetDashboardInsights(
        [FromQuery(Name = "month")] string? queryMonth = null,
        [FromQuery(Name = "year")] int? queryYear = null)
    {
        if (!IsValidPeriod(queryMonth, queryYear))
            return BadRequest(new { message = "Month must be a valid three-letter abbreviation and include a year." });
        return Ok(await _financialService.GetDashboardInsightsAsync(
            queryMonth,
            queryYear,
            HttpContext.RequestAborted));
    }

    // PUT: api/financial/settings
    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateSettingsDto updateDto)
    {
        var validationError = await _financialService.UpdateSettingsAsync(
            ToUpdate(updateDto),
            HttpContext.RequestAborted,
            updateDto.Seen is null ? null : ToUpdate(updateDto.Seen));
        if (validationError != null)
        {
            return BadRequest(new { message = validationError });
        }
        return NoContent();
    }

    private static FinancialSettingsUpdate ToUpdate(BudgetSettingsDto dto) => new(
        dto.TargetStabilityFund,
        dto.EssentialsAlloc,
        dto.GrowthAlloc,
        dto.StabilityAlloc,
        dto.RewardsAlloc,
        dto.CycleDay,
        null,
        null,
        dto.Currency,
        dto.StabilityOverflowRedirect,
        dto.EffectiveAt);

    // PUT: api/financial/dark-mode
    [HttpPut("dark-mode")]
    [NoFinancialRefresh]
    public async Task<IActionResult> UpdateDarkMode([FromBody] UpdateDarkModeDto dto)
    {
        await _financialService.UpdateDarkModeAsync(dto.DarkMode, HttpContext.RequestAborted);
        return NoContent();
    }

    // PUT: api/financial/hide-sensitive
    [HttpPut("hide-sensitive")]
    [NoFinancialRefresh]
    public async Task<IActionResult> UpdateHideSensitive([FromBody] UpdateHideSensitiveDto dto)
    {
        await _financialService.UpdateHideSensitiveAsync(dto.HideSensitive, HttpContext.RequestAborted);
        return NoContent();
    }

    // PUT: api/financial/summary-seen
    [HttpPut("summary-seen")]
    [NoFinancialRefresh]
    public async Task<IActionResult> UpdateSummarySeen([FromBody] UpdateSummarySeenDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.CycleKey) &&
            !System.Text.RegularExpressions.Regex.IsMatch(dto.CycleKey, "^[0-9]{4}-[0-9]{2}$"))
        {
            return BadRequest(new { message = "Cycle key must be in yyyy-MM format." });
        }
        await _financialService.UpdateSummarySeenAsync(dto.CycleKey, HttpContext.RequestAborted);
        return NoContent();
    }

    // POST: api/financial/select-period
    [HttpPost("select-period")]
    [RefreshSlices(RefreshSliceNames.Core)]
    public async Task<IActionResult> SelectPeriod([FromBody] SelectPeriodDto periodDto)
    {
        if (!IsValidPeriod(periodDto.SelectedMonth, periodDto.SelectedYear))
            return BadRequest(new { message = "Month must be a valid three-letter abbreviation and include a year." });
        await _financialService.SelectPeriodAsync(
            periodDto.SelectedMonth,
            periodDto.SelectedYear,
            HttpContext.RequestAborted);
        return NoContent();
    }

    private static bool IsValidPeriod(string? month, int? year)
    {
        if (month == null && year == null) return true;
        return year.HasValue && year.Value > 0 && month != null &&
            FinancialConstants.MonthAbbreviations.Contains(month, StringComparer.Ordinal);
    }
}

public class BudgetSettingsDto
{
    public string TargetStabilityFund { get; set; } = string.Empty;
    public decimal EssentialsAlloc { get; set; }
    public decimal GrowthAlloc { get; set; }
    public decimal StabilityAlloc { get; set; }
    public decimal RewardsAlloc { get; set; }
    public int CycleDay { get; set; }
    public bool? DarkMode { get; set; }
    public bool? HideSensitive { get; set; }
    public string Currency { get; set; } = "USD";
    [System.Text.Json.Serialization.JsonPropertyName("stabilityOverflowRedirect")]
    public string? StabilityOverflowRedirect { get; set; }
    // When the user made the change; an offline save sends its queue time. Bounded server-side.
    public string? EffectiveAt { get; set; }
}

public sealed class UpdateSettingsDto : BudgetSettingsDto
{
    // The settings as the device had them when the save was made. What the save left as it was then
    // is no part of it, so a change made on another device meanwhile stays.
    [ValidateNever]
    public BudgetSettingsDto? Seen { get; set; }
}

public class UpdateDarkModeDto
{
    [System.Text.Json.Serialization.JsonRequired]
    public bool? DarkMode { get; set; }
}

public class UpdateHideSensitiveDto
{
    public bool HideSensitive { get; set; }
}

public class UpdateSummarySeenDto
{
    public string? CycleKey { get; set; }
}

public class SelectPeriodDto
{
    public string SelectedMonth { get; set; } = string.Empty;
    public int SelectedYear { get; set; }
}
