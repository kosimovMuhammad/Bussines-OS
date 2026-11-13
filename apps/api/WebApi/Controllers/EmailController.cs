using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("email")]
[Authorize]
[RequireModule(ModuleName.Email)]
public class EmailController(
    IEmailService emailService,
    ICurrentUserContext currentUser,
    IValidator<SendEmailRequest> sendValidator,
    IConfiguration configuration,
    ILogger<EmailController> logger) : ControllerBase
{
    [HttpGet("connect/gmail")]
    [ProducesResponseType<OAuthUrlDto>(StatusCodes.Status200OK)]
    public IActionResult ConnectGmail() =>
        Ok(new OAuthUrlDto(emailService.GetGmailAuthUrl(currentUser.UserId!, currentUser.CompanyId!)));

    // Google sends the browser here after consent. The browser is sent straight back to
    // Settings -> Integrations -> Email with ?mailbox=gmail&mailboxStatus=connected|error[&mailboxError=<code>]
    // (never a raw JSON page). Parameters are optional: "Cancel" on the consent screen arrives as ?error=access_denied.
    [HttpGet("connect/gmail/callback")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    public Task<IActionResult> GmailCallback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken ct) =>
        CallbackAsync("gmail", code, state, error, () => emailService.HandleGmailCallbackAsync(code!, state!, ct));

    private async Task<IActionResult> CallbackAsync(string mailbox, string? code, string? state, string? error, Func<Task> handle)
    {
        var frontendUrl = (configuration["FRONTEND_URL"] ?? "https://localhost:5173").TrimEnd('/');
        string Back(string status, string? reason = null) =>
            $"{frontendUrl}/settings/integrations?mailbox={mailbox}&mailboxStatus={status}" +
            (reason is null ? "" : $"&mailboxError={Uri.EscapeDataString(reason)}");

        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
        {
            logger.LogInformation("{Mailbox} OAuth callback without a code: error={Error}", mailbox, error);
            return Redirect(Back("error", error == "access_denied" ? "access_denied" : "provider_error"));
        }

        try
        {
            await handle();
            return Redirect(Back("connected"));
        }
        catch (UnauthorizedAppException)
        {
            return Redirect(Back("error", "invalid_state")); // the link expired or was not ours
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Mailbox} OAuth callback failed", mailbox);
            return Redirect(Back("error", "provider_error"));
        }
    }

    [HttpGet("connect/outlook")]
    [ProducesResponseType<OAuthUrlDto>(StatusCodes.Status200OK)]
    public IActionResult ConnectOutlook() =>
        Ok(new OAuthUrlDto(emailService.GetOutlookAuthUrl(currentUser.UserId!, currentUser.CompanyId!)));

    [HttpGet("connect/outlook/callback")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    public Task<IActionResult> OutlookCallback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken ct) =>
        CallbackAsync("outlook", code, state, error, () => emailService.HandleOutlookCallbackAsync(code!, state!, ct));

    [HttpPost("send")]
    [ProducesResponseType<SuccessDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Send(SendEmailRequest request, CancellationToken ct)
    {
        await sendValidator.ValidateAndThrowAppAsync(request, ct);
        await emailService.SendAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct);
        return Ok(new SuccessDto(true));
    }
}
