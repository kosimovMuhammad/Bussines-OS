using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Attendance;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Attendance: everyone who can open the dashboard starts and finishes their own working day (so the writes
// only need dashboard.read); the team report and the schedule are role-checked in the service.
[ApiController]
[Route("attendance")]
[Authorize]
[RequireModule(ModuleName.Dashboard)]
public class AttendanceController(
    AttendanceService attendance,
    SalesRatingService rating,
    ICurrentUserContext currentUser,
    IValidator<StartWorkDayRequest> startValidator,
    IValidator<EndWorkDayRequest> endValidator,
    IValidator<UpdateWorkScheduleRequest> scheduleValidator) : ControllerBase
{
    [HttpGet("me")]
    [ProducesResponseType<MyWorkDayDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Me(CancellationToken ct) =>
        Ok(await attendance.GetMineAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpPost("start")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<MyWorkDayDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Start(StartWorkDayRequest request, CancellationToken ct)
    {
        await startValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await attendance.StartAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    [HttpPost("pause")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<MyWorkDayDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Pause(CancellationToken ct) =>
        Ok(await attendance.PauseAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpPost("resume")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<MyWorkDayDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Resume(CancellationToken ct) =>
        Ok(await attendance.ResumeAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpPost("end")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<MyWorkDayDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> End(EndWorkDayRequest request, CancellationToken ct)
    {
        await endValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await attendance.EndAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    // Owner/Admin/Manager see the team; anyone else gets only their own days.
    [HttpGet]
    [ProducesResponseType<AttendanceReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Report([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? userId, [FromQuery] string? branchId, CancellationToken ct) =>
        Ok(await attendance.ReportAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role, from, to, userId, branchId, ct));

    [HttpGet("schedule")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Schedule(CancellationToken ct) =>
        Ok(await attendance.GetScheduleAsync(currentUser.CompanyId!, ct));

    [HttpPut("schedule")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateSchedule(UpdateWorkScheduleRequest request, CancellationToken ct)
    {
        await scheduleValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await attendance.UpdateScheduleAsync(currentUser.CompanyId!, currentUser.Role, request, ct));
    }

    // The sales leaderboard: won deals, conversion, tasks, messages and hours per person for the period.
    [HttpGet("rating")]
    [ProducesResponseType<SalesRatingDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Rating([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct) =>
        Ok(await rating.GetAsync(currentUser.CompanyId!, from, to, ct));
}
