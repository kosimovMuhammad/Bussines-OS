using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Tasks;
using BusinessOS.Domain.Entities;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels.Activity;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("tasks")]
[Authorize]
[RequireModule(ModuleName.Tasks)]
public class TasksController(
    ITasksService tasksService,
    ITimeEntriesService timeEntriesService,
    IArchiveService archiveService,
    ICurrentUserContext currentUser,
    IValidator<CreateTaskRequest> createValidator,
    IValidator<UpdateTaskRequest> updateValidator,
    IValidator<UpdateTaskStatusRequest> updateStatusValidator,
    IValidator<BulkUpdateTasksRequest> bulkUpdateValidator,
    IValidator<BulkDeleteRequest> bulkDeleteValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<TaskDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryTasksRequest query, CancellationToken ct) =>
        Ok(await tasksService.ListAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role!.Value, query, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<TaskDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await tasksService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpGet("{id}/timeline")]
    [ProducesResponseType<IReadOnlyList<TimelineEventDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Timeline(string id, CancellationToken ct) =>
        Ok(await tasksService.GetTimelineAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateTaskRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await tasksService.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateTaskRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await tasksService.UpdateAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role!.Value, id, request, ct));
    }

    [HttpPatch("{id}/status")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateStatus(string id, UpdateTaskStatusRequest request, CancellationToken ct)
    {
        await updateStatusValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await tasksService.UpdateStatusAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await tasksService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPatch("{id}/archive")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Archive(string id, CancellationToken ct)
    {
        await archiveService.ArchiveAsync<TaskItem>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/restore")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Restore(string id, CancellationToken ct)
    {
        await archiveService.RestoreAsync<TaskItem>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("bulk-update")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<BulkOperationResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkUpdate(BulkUpdateTasksRequest request, CancellationToken ct)
    {
        await bulkUpdateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await tasksService.BulkUpdateAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role!.Value, request.Ids, request.Patch, ct));
    }

    [HttpPost("bulk-delete")]
    [RequireAction(PermissionAction.Delete)]
    [ProducesResponseType<BulkOperationResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkDelete(BulkDeleteRequest request, CancellationToken ct)
    {
        await bulkDeleteValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await tasksService.BulkDeleteAsync(currentUser.CompanyId!, request.Ids, ct));
    }

    [HttpGet("export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Export(CancellationToken ct)
    {
        var csv = await tasksService.ExportCsvAsync(currentUser.CompanyId!, ct);
        return File(Encoding.UTF8.GetBytes(csv), "text/csv", $"tasks-{DateTime.UtcNow:yyyyMMddHHmmss}.csv");
    }

    [HttpPost("import")]
    [RequireAction(PermissionAction.Create)]
    [ProducesResponseType<ImportResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Import(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body);
        var csvContent = await reader.ReadToEndAsync(ct);
        return Ok(await tasksService.ImportCsvAsync(currentUser.CompanyId!, csvContent, ct));
    }

    [HttpGet("time/active")]
    [ProducesResponseType<TimeEntryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetActiveTimer(CancellationToken ct) =>
        Ok(await timeEntriesService.GetActiveAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpPost("{id}/time/start")]
    [ProducesResponseType<TimeEntryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StartTimer(string id, [FromBody] StartTimeRequest? request, CancellationToken ct) =>
        Ok(await timeEntriesService.StartAsync(currentUser.CompanyId!, currentUser.UserId!, id, request ?? new StartTimeRequest(null), ct));

    [HttpPost("{id}/time/stop")]
    [ProducesResponseType<TimeEntryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StopTimer(string id, CancellationToken ct) =>
        Ok(await timeEntriesService.StopAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct));

    [HttpGet("{id}/time")]
    [ProducesResponseType<IReadOnlyList<TimeEntryDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListTimeEntries(string id, CancellationToken ct) =>
        Ok(await timeEntriesService.ListForTaskAsync(currentUser.CompanyId!, id, ct));

    [HttpDelete("{id}/time/{entryId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RemoveTimeEntry(string id, string entryId, CancellationToken ct)
    {
        await timeEntriesService.RemoveAsync(currentUser.CompanyId!, id, entryId, ct);
        return NoContent();
    }
}
