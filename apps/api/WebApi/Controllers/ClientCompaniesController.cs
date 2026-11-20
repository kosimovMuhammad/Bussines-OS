using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

/// <summary>Client organisations (B2B): their people, deals and debt. Same permissions as contacts.</summary>
[ApiController]
[Route("client-companies")]
[Authorize]
[RequireModule(ModuleName.Contacts)]
public class ClientCompaniesController(
    ClientCompaniesService service,
    ICurrentUserContext currentUser,
    IValidator<CreateClientCompanyRequest> createValidator,
    IValidator<UpdateClientCompanyRequest> updateValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<PagedResult<ClientCompanyDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryClientCompaniesRequest query, CancellationToken ct) =>
        Ok(await service.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<ClientCompanyDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await service.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<ClientCompanyDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateClientCompanyRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await service.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<ClientCompanyDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateClientCompanyRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await service.UpdateAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await service.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/contacts")]
    [RequireAction(PermissionAction.Update)]
    public async Task<IActionResult> Link(string id, LinkContactRequest request, CancellationToken ct)
    {
        await service.LinkContactAsync(currentUser.CompanyId!, id, request.ContactId, ct);
        return NoContent();
    }

    [HttpDelete("{id}/contacts/{contactId}")]
    [RequireAction(PermissionAction.Update)]
    public async Task<IActionResult> Unlink(string id, string contactId, CancellationToken ct)
    {
        await service.UnlinkContactAsync(currentUser.CompanyId!, id, contactId, ct);
        return NoContent();
    }

    /// <summary>Turns the company names typed on contacts into client companies and links the contacts.</summary>
    [HttpPost("import-from-contacts")]
    [RequireAction(PermissionAction.Create)]
    [ProducesResponseType<ImportClientCompaniesResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Import(CancellationToken ct) =>
        Ok(await service.ImportFromContactsAsync(currentUser.CompanyId!, ct));
}
