using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Inventory;
using BusinessOS.Domain.Entities;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("purchase-orders")]
[Authorize]
[RequireModule(ModuleName.PurchaseOrders)]
public class PurchaseOrdersController(
    IPurchaseOrdersService purchaseOrdersService,
    IArchiveService archiveService,
    ICurrentUserContext currentUser,
    IValidator<CreatePurchaseOrderRequest> createValidator,
    IValidator<UpdatePurchaseOrderRequest> updateValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<PagedResult<PurchaseOrderDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryPurchaseOrdersRequest query, CancellationToken ct) =>
        Ok(await purchaseOrdersService.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<PurchaseOrderDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await purchaseOrdersService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<PurchaseOrderDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreatePurchaseOrderRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await purchaseOrdersService.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<PurchaseOrderDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdatePurchaseOrderRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await purchaseOrdersService.UpdateAsync(currentUser.CompanyId!, currentUser.UserId, id, request, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await purchaseOrdersService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPatch("{id}/archive")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Archive(string id, CancellationToken ct)
    {
        await archiveService.ArchiveAsync<PurchaseOrder>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/restore")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Restore(string id, CancellationToken ct)
    {
        await archiveService.RestoreAsync<PurchaseOrder>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }
}
