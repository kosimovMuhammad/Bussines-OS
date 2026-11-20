using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using BusinessOS.WebApi.RateLimiting;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BusinessOS.WebApi.Controllers;

// Mass mailings over SMS / WhatsApp / Telegram / email. Sending needs communications.create plus an
// Owner/Admin/Manager role (checked in the service).
[ApiController]
[Route("campaigns")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class CampaignsController(
    CampaignsService campaigns,
    ICurrentUserContext currentUser,
    IValidator<CampaignPreviewRequest> previewValidator,
    IValidator<CreateCampaignRequest> createValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CampaignDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await campaigns.ListAsync(currentUser.CompanyId!, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<CampaignDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await campaigns.GetAsync(currentUser.CompanyId!, id, ct));

    // How many contacts the audience matches and how many the channel can reach; sends nothing.
    [HttpPost("preview")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<CampaignPreviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Preview(CampaignPreviewRequest request, CancellationToken ct)
    {
        await previewValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await campaigns.PreviewAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPost]
    [ProducesResponseType<CampaignDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateCampaignRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await campaigns.CreateAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role, request, ct));
    }

    [HttpPost("{id}/cancel")]
    [ProducesResponseType<CampaignDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct) =>
        Ok(await campaigns.CancelAsync(currentUser.CompanyId!, currentUser.Role, id, ct));
}

// Website lead forms (setup). Visitors use PublicWebFormsController.
[ApiController]
[Route("web-forms")]
[Authorize]
[RequireModule(ModuleName.Contacts)]
public class WebFormsController(WebFormsService forms, ICurrentUserContext currentUser, IValidator<WebFormInput> validator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<WebFormDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await forms.ListAsync(currentUser.CompanyId!, ct));

    [HttpPost]
    [ProducesResponseType<WebFormDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(WebFormInput input, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(input, ct);
        return Ok(await forms.CreateAsync(currentUser.CompanyId!, currentUser.Role, input, ct));
    }

    [HttpPut("{id}")]
    [ProducesResponseType<WebFormDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, WebFormInput input, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(input, ct);
        return Ok(await forms.UpdateAsync(currentUser.CompanyId!, currentUser.Role, id, input, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await forms.RemoveAsync(currentUser.CompanyId!, currentUser.Role, id, ct);
        return NoContent();
    }
}

// The public side of a website form: no login, rate-limited per IP, addressed by the form's public key.
[ApiController]
[Route("public/forms")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.Forms)]
public class PublicWebFormsController(WebFormsService forms, IValidator<WebFormSubmitRequest> validator) : ControllerBase
{
    [HttpGet("{key}")]
    [ProducesResponseType<PublicWebFormDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string key, CancellationToken ct) =>
        Ok(await forms.GetPublicAsync(key, ct));

    [HttpPost("{key}")]
    [ProducesResponseType<WebFormSubmitResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Submit(string key, WebFormSubmitRequest request, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await forms.SubmitAsync(key, request, ct));
    }
}

// Online booking pages (setup and the team's list of bookings). Clients use PublicBookingController.
[ApiController]
[Route("booking-pages")]
[Authorize]
[RequireModule(ModuleName.Calendar)]
public class BookingPagesController(BookingsService bookings, ICurrentUserContext currentUser, IValidator<BookingPageInput> validator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<BookingPageDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await bookings.ListAsync(currentUser.CompanyId!, ct));

    [HttpGet("{id}/bookings")]
    [ProducesResponseType<IReadOnlyList<BookingDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Bookings(string id, CancellationToken ct) =>
        Ok(await bookings.BookingsAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<BookingPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(BookingPageInput input, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(input, ct);
        return Ok(await bookings.CreateAsync(currentUser.CompanyId!, currentUser.Role, input, ct));
    }

    [HttpPut("{id}")]
    [ProducesResponseType<BookingPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, BookingPageInput input, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(input, ct);
        return Ok(await bookings.UpdateAsync(currentUser.CompanyId!, currentUser.Role, id, input, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await bookings.RemoveAsync(currentUser.CompanyId!, currentUser.Role, id, ct);
        return NoContent();
    }
}

// The public side of online booking: no login, rate-limited per IP, addressed by the page's public key.
[ApiController]
[Route("public/booking")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.Forms)]
public class PublicBookingController(BookingsService bookings, IValidator<BookRequest> validator) : ControllerBase
{
    [HttpGet("{key}")]
    [ProducesResponseType<PublicBookingPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string key, CancellationToken ct) =>
        Ok(await bookings.GetPublicAsync(key, ct));

    [HttpGet("{key}/slots")]
    [ProducesResponseType<IReadOnlyList<BookingSlotDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Slots(string key, [FromQuery] string serviceId, [FromQuery] DateOnly date, [FromQuery] string? staffId, CancellationToken ct) =>
        Ok(await bookings.SlotsAsync(key, serviceId, date, staffId, ct));

    [HttpPost("{key}")]
    [ProducesResponseType<BookingConfirmationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Book(string key, BookRequest request, CancellationToken ct)
    {
        await validator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await bookings.BookAsync(key, request, ct));
    }
}
