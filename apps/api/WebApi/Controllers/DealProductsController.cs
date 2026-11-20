using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

/// <summary>Goods and services on a deal (the deal value follows their total).</summary>
[ApiController]
[Route("deals/{dealId}/products")]
[Authorize]
[RequireModule(ModuleName.Deals)]
public class DealProductsController(
    DealProductsService service,
    ICurrentUserContext currentUser,
    IValidator<ReplaceDealProductsRequest> validator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<DealProductsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string dealId, CancellationToken ct) =>
        Ok(await service.GetAsync(currentUser.CompanyId!, dealId, ct));

    /// <summary>Replaces all rows at once (the editor saves the whole table).</summary>
    [HttpPut]
    [ProducesResponseType<DealProductsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Replace(string dealId, ReplaceDealProductsRequest request, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await service.ReplaceAsync(currentUser.CompanyId!, dealId, request, ct));
    }
}
