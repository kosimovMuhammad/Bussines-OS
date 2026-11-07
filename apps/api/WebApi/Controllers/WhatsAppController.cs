using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("whatsapp")]
[Authorize]
[RequireModule(ModuleName.WhatsApp)]
public class WhatsAppController(
    IWhatsAppService whatsAppService,
    IWhatsAppTemplateService templates,
    ICurrentUserContext currentUser,
    IWhatsAppOnboardingService onboardingService,
    IValidator<CompleteWhatsAppEmbeddedSignupRequest> completeValidator,
    IValidator<WhatsAppSignupClientEventRequest> clientEventValidator,
    IValidator<SendWhatsAppRequest> sendValidator,
    IValidator<SendPlatformWhatsAppTextRequest> sendPlatformTextValidator,
    IValidator<SendPlatformWhatsAppTemplateRequest> sendPlatformTemplateValidator) : ControllerBase
{
    [HttpGet("accounts")]
    [ProducesResponseType<IReadOnlyList<WhatsAppAccountDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAccounts(CancellationToken ct) =>
        Ok(await whatsAppService.ListAccountsAsync(currentUser.CompanyId!, ct));

    // APPROVED message templates of the connected WABA (from Meta, cached ~5 min). accountId optional (default: newest active).
    // Send one with POST /conversations/{id}/messages { whatsAppTemplate: { name, languageCode, variables, ... } }.
    [HttpGet("templates")]
    [ProducesResponseType<IReadOnlyList<WhatsAppTemplateDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListTemplates([FromQuery] string? accountId, CancellationToken ct) =>
        Ok(await templates.ListAsync(currentUser.CompanyId!, accountId, ct));

    // There is deliberately no POST/PATCH on /accounts: accounts are created only by Meta
    // Embedded Signup (below) - users never type a phone_number_id, WABA id or token.
    [HttpDelete("accounts/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RemoveAccount(string id, CancellationToken ct)
    {
        await whatsAppService.RemoveAccountAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct);
        return NoContent();
    }

    // ---- Meta Embedded Signup (the only way to connect a number) -------------------------------

    // Everything FB.login needs + a signed state. `locale` (en/ru/tj) rides in the state.
    [HttpGet("embedded-signup/config")]
    [ProducesResponseType<WhatsAppEmbeddedSignupConfigDto>(StatusCodes.Status200OK)]
    public IActionResult EmbeddedSignupConfig([FromQuery] string? locale) =>
        Ok(onboardingService.GetConfig(currentUser.UserId!, currentUser.CompanyId!, locale));

    // Called right after the popup returns a code. Body is camelCase JSON: { code, state, session }
    // where session mirrors the WA_EMBEDDED_SIGNUP message event (all fields are hints only).
    [HttpPost("embedded-signup/complete")]
    [ProducesResponseType<WhatsAppConnectResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CompleteEmbeddedSignup(CompleteWhatsAppEmbeddedSignupRequest request, CancellationToken ct)
    {
        await completeValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await onboardingService.CompleteAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    // Popup CANCEL / ERROR events, so failures and Meta's session id are logged server-side; the
    // response is the stable error code + English fallback text for the UI.
    [HttpPost("embedded-signup/client-event")]
    [ProducesResponseType<WhatsAppSignupClientEventResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ReportEmbeddedSignupClientEvent(WhatsAppSignupClientEventRequest request, CancellationToken ct)
    {
        await clientEventValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(onboardingService.ReportClientEvent(currentUser.CompanyId!, currentUser.UserId!, request));
    }

    // Re-runs register / webhook subscription for an account left in NeedsAttention.
    [HttpPost("accounts/{id}/retry")]
    [ProducesResponseType<WhatsAppConnectResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RetryAccount(string id, CancellationToken ct) =>
        Ok(await onboardingService.RetryAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct));

    [HttpPost("send")]
    [ProducesResponseType<SuccessDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Send(SendWhatsAppRequest request, CancellationToken ct)
    {
        await sendValidator.ValidateAndThrowAppAsync(request, ct);
        await whatsAppService.SendAsync(currentUser.CompanyId!, request, ct);
        return Ok(new SuccessDto(true));
    }

    // Platform mode sends from the platform's own WhatsApp number (not a tenant's connected
    // account). The [RequireAction(Read)] override makes the coarse RBAC gate a passthrough -
    // same pattern as PlansController's platform-admin-only mutations - the real check is
    // WhatsAppService.EnsurePlatformAdminAsync.
    [HttpPost("platform/send/text")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<WhatsAppSendResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SendPlatformText(SendPlatformWhatsAppTextRequest request, CancellationToken ct)
    {
        await sendPlatformTextValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await whatsAppService.SendPlatformTextMessageAsync(currentUser.UserId!, request, ct));
    }

    [HttpPost("platform/send/template")]
    [RequireAction(PermissionAction.Read)]
    [ProducesResponseType<WhatsAppSendResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SendPlatformTemplate(SendPlatformWhatsAppTemplateRequest request, CancellationToken ct)
    {
        await sendPlatformTemplateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await whatsAppService.SendPlatformTemplateMessageAsync(currentUser.UserId!, request, ct));
    }
}
