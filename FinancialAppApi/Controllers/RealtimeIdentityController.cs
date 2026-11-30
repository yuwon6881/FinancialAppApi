using FinancialAppApi.Database;
using FinancialAppApi.Filters;
using Microsoft.AspNetCore.Mvc;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/realtime/identity")]
[AuthorizeToken]
[NoFinancialRefresh]
public sealed class RealtimeIdentityController(AppDbContext database) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Get() => Ok(new { userId = database.RequireCurrentUserId() });
}
