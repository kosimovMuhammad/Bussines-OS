using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Analytics;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// ABC analysis of clients and products, and the clients who stopped buying. Reading needs analytics.read;
// creating the follow-up tasks needs tasks.create.
[ApiController]
[Route("client-analytics")]
[Authorize]
[RequireModule(ModuleName.Analytics)]
public class ClientAnalyticsController(ClientAnalyticsService analytics, ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("abc/clients")]
    [ProducesResponseType<AbcReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AbcClients([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct) =>
        Ok(await analytics.AbcClientsAsync(currentUser.CompanyId!, from, to, ct));

    [HttpGet("abc/products")]
    [ProducesResponseType<AbcReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AbcProducts([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct) =>
        Ok(await analytics.AbcProductsAsync(currentUser.CompanyId!, from, to, ct));

    [HttpGet("lost")]
    [ProducesResponseType<LostClientsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Lost([FromQuery] int? minDays, CancellationToken ct) =>
        Ok(await analytics.LostClientsAsync(currentUser.CompanyId!, minDays, ct));
}

[ApiController]
[Route("client-analytics/follow-up-tasks")]
[Authorize]
[RequireModule(ModuleName.Tasks)]
public class ClientFollowUpController(
    ClientAnalyticsService analytics,
    ICurrentUserContext currentUser,
    IValidator<FollowUpTasksRequest> validator) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<FollowUpTasksResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(FollowUpTasksRequest request, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await analytics.CreateFollowUpTasksAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }
}
