using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Finance;
using BusinessOS.Domain.Entities;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("expenses")]
[Authorize]
[RequireModule(ModuleName.Expenses)]
public class ExpensesController(
    IExpensesService expensesService,
    IArchiveService archiveService,
    ICurrentUserContext currentUser,
    IValidator<CreateExpenseRequest> createValidator,
    IValidator<UpdateExpenseRequest> updateValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<PagedResult<ExpenseDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryExpensesRequest query, CancellationToken ct) =>
        Ok(await expensesService.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpGet("summary")]
    [ProducesResponseType<ExpenseSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary([FromQuery] string? currency, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct = default) =>
        Ok(await expensesService.SummaryAsync(currentUser.CompanyId!, currency ?? "TJS", from, to, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<ExpenseDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await expensesService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<ExpenseDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateExpenseRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await expensesService.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<ExpenseDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateExpenseRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await expensesService.UpdateAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await expensesService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPatch("{id}/archive")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Archive(string id, CancellationToken ct)
    {
        await archiveService.ArchiveAsync<Expense>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/restore")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Restore(string id, CancellationToken ct)
    {
        await archiveService.RestoreAsync<Expense>(currentUser.CompanyId!, id, ct);
        return NoContent();
    }
}
