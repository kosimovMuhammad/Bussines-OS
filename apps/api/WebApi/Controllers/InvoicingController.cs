using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Invoicing;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Sales;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("invoices")]
[Authorize]
[RequireModule(ModuleName.Invoices)]
public class InvoicingController(
    IInvoicingService invoicingService,
    ICurrentUserContext currentUser,
    IValidator<CreateInvoiceRequest> createValidator,
    IValidator<UpdateInvoiceRequest> updateValidator,
    IValidator<UpdateInvoiceStatusRequest> updateStatusValidator,
    IValidator<CreatePaymentRequest> createPaymentValidator,
    DashboardHomeService dashboardHome,
    InvoiceShippingService shipping) : ControllerBase
{
    // Payment reminder to the client (e-mail through the connected mailbox, otherwise WhatsApp).
    [HttpPost("{id}/remind")]
    [ProducesResponseType<BusinessOS.Application.ViewModels.Analytics.DashboardRemindResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Remind(string id, CancellationToken ct) =>
        Ok(await dashboardHome.RemindAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct));

    [HttpGet]
    [ProducesResponseType<PagedResult<InvoiceDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryInvoicesRequest query, CancellationToken ct) =>
        Ok(await invoicingService.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpGet("summary")]
    [ProducesResponseType<InvoiceSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary([FromQuery] string? currency, [FromQuery] int months = 6, CancellationToken ct = default) =>
        Ok(await invoicingService.SummaryAsync(currentUser.CompanyId!, currency ?? "TJS", months, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<InvoiceDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await invoicingService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<InvoiceDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateInvoiceRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await invoicingService.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<InvoiceDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateInvoiceRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await invoicingService.UpdateAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpPatch("{id}/status")]
    [ProducesResponseType<InvoiceDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateStatus(string id, UpdateInvoiceStatusRequest request, CancellationToken ct)
    {
        await updateStatusValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await invoicingService.UpdateStatusAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await invoicingService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpGet("{id}/payments")]
    [ProducesResponseType<IReadOnlyList<PaymentDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPayments(string id, CancellationToken ct) =>
        Ok(await invoicingService.ListPaymentsAsync(currentUser.CompanyId!, id, ct));

    // Invoice for a deal's client with a copy of the deal's goods (or one row for the deal value).
    [HttpPost("from-deal/{dealId}")]
    [ProducesResponseType<InvoiceDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateFromDeal(string dealId, CreateInvoiceFromDealRequest request, CancellationToken ct) =>
        Ok(await invoicingService.CreateFromDealAsync(currentUser.CompanyId!, dealId, request, ct));

    // The invoice's catalogue goods leave the chosen warehouse (stock-out "sale"), once.
    [HttpPost("{id}/ship")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<ShipInvoiceResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Ship(string id, ShipInvoiceRequest request, CancellationToken ct) =>
        Ok(await shipping.ShipAsync(currentUser.CompanyId!, currentUser.UserId, id, request, ct));

    [HttpPost("{id}/payments")]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AddPayment(string id, CreatePaymentRequest request, CancellationToken ct)
    {
        await createPaymentValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await invoicingService.AddPaymentAsync(currentUser.CompanyId!, id, request, ct));
    }
}
