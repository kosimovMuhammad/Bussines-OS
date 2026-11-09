using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Domain.Entities;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels.Activity;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("contacts")]
[Authorize]
[RequireModule(ModuleName.Contacts)]
public class ContactsController(
    IContactsService contactsService,
    IArchiveService archiveService,
    ICurrentUserContext currentUser,
    IValidator<CreateContactRequest> createValidator,
    IValidator<UpdateContactRequest> updateValidator,
    IValidator<BulkUpdateContactsRequest> bulkUpdateValidator,
    IValidator<BulkDeleteRequest> bulkDeleteValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<PagedResult<ContactDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryContactsRequest query, CancellationToken ct) =>
        Ok(await contactsService.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<ContactDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await contactsService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpGet("{id}/timeline")]
    [ProducesResponseType<IReadOnlyList<TimelineEventDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Timeline(string id, CancellationToken ct) =>
        Ok(await contactsService.GetTimelineAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<ContactDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateContactRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await contactsService.CreateAsync(currentUser.CompanyId!, request, currentUser.Role!.Value, currentUser.BranchId, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<ContactDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateContactRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await contactsService.UpdateAsync(currentUser.CompanyId!, id, request, currentUser.Role!.Value, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await contactsService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPatch("{id}/archive")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Archive(string id, CancellationToken ct)
    {
        await archiveService.ArchiveAsync<Contact>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/restore")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Restore(string id, CancellationToken ct)
    {
        await archiveService.RestoreAsync<Contact>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("bulk-update")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<BulkOperationResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkUpdate(BulkUpdateContactsRequest request, CancellationToken ct)
    {
        await bulkUpdateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await contactsService.BulkUpdateAsync(currentUser.CompanyId!, request.Ids, request.Patch, currentUser.Role!.Value, request.RowVersions, ct));
    }

    [HttpPost("bulk-delete")]
    [RequireAction(PermissionAction.Delete)]
    [ProducesResponseType<BulkOperationResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkDelete(BulkDeleteRequest request, CancellationToken ct)
    {
        await bulkDeleteValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await contactsService.BulkDeleteAsync(currentUser.CompanyId!, request.Ids, ct));
    }

    [HttpGet("export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Export(CancellationToken ct)
    {
        var csv = await contactsService.ExportCsvAsync(currentUser.CompanyId!, ct);
        return File(Encoding.UTF8.GetBytes(csv), "text/csv", $"contacts-{DateTime.UtcNow:yyyyMMddHHmmss}.csv");
    }

    [HttpPost("import")]
    [RequireAction(PermissionAction.Create)]
    [ProducesResponseType<ImportResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Import(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body);
        var csvContent = await reader.ReadToEndAsync(ct);
        return Ok(await contactsService.ImportCsvAsync(currentUser.CompanyId!, csvContent, ct));
    }
}
