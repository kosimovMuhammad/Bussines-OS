using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels.Analytics;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("dashboard")]
[Authorize]
[RequireModule(ModuleName.Dashboard)]
public class AnalyticsController(IAnalyticsService analyticsService, DashboardHomeService home, ICurrentUserContext currentUser) : ControllerBase
{
    // The home dashboard in one call; branchId limits every number to one branch.
    [HttpGet("home")]
    [ProducesResponseType<DashboardHomeDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Home([FromQuery] string? branchId, CancellationToken ct) =>
        Ok(await home.GetAsync(currentUser.CompanyId!, currentUser.UserId!, branchId, ct: ct));

    [HttpGet]
    [ProducesResponseType<DashboardOverviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Overview(CancellationToken ct) =>
        Ok(await analyticsService.GetOverviewAsync(currentUser.CompanyId!, ct));

    [HttpGet("sales")]
    [RequireModule(ModuleName.Analytics)]
    [ProducesResponseType<SalesAnalyticsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Sales(CancellationToken ct) =>
        Ok(await analyticsService.GetSalesAsync(currentUser.CompanyId!, ct));

    [HttpGet("revenue")]
    [RequireModule(ModuleName.Analytics)]
    [ProducesResponseType<RevenueAnalyticsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Revenue(CancellationToken ct) =>
        Ok(await analyticsService.GetRevenueAsync(currentUser.CompanyId!, ct));

    [HttpGet("tasks")]
    [RequireModule(ModuleName.Analytics)]
    [ProducesResponseType<TaskStatsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Tasks(CancellationToken ct) =>
        Ok(await analyticsService.GetTaskStatsAsync(currentUser.CompanyId!, ct));

    [HttpGet("activity-feed")]
    [ProducesResponseType<IReadOnlyList<ActivityFeedItemDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ActivityFeed(CancellationToken ct) =>
        Ok(await analyticsService.GetActivityFeedAsync(currentUser.CompanyId!, ct));

    [HttpGet("finance")]
    [RequireModule(ModuleName.Analytics)]
    [ProducesResponseType<FinanceAnalyticsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Finance(CancellationToken ct) =>
        Ok(await analyticsService.GetFinanceAsync(currentUser.CompanyId!, ct));

    [HttpGet("upcoming-meetings")]
    [ProducesResponseType<IReadOnlyList<UpcomingMeetingDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpcomingMeetings(CancellationToken ct) =>
        Ok(await analyticsService.GetUpcomingMeetingsAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpGet("forecast")]
    [RequireModule(ModuleName.Analytics)]
    [ProducesResponseType<ForecastDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Forecast(CancellationToken ct) =>
        Ok(await analyticsService.GetForecastAsync(currentUser.CompanyId!, ct));
}
