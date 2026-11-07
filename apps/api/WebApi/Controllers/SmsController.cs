using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Enums;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// SMS gateway connections (Owner/Admin). Sending goes through the unified POST /conversations/{id}/messages.
[ApiController]
[Route("sms")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class SmsController(ISmsService sms, ICurrentUserContext currentUser, IValidator<ConnectSmsAccountRequest> connectValidator) : ControllerBase
{
    [HttpGet("providers")]
    [ProducesResponseType<IReadOnlyList<SmsProviderDto>>(StatusCodes.Status200OK)]
    public IActionResult Providers() => Ok(sms.ListProviders());

    [HttpGet("accounts")]
    [ProducesResponseType<IReadOnlyList<SmsAccountDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Accounts(CancellationToken ct) =>
        Ok(await sms.ListAccountsAsync(currentUser.CompanyId!, ct));

    [HttpPost("accounts")]
    [ProducesResponseType<SmsAccountDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Connect(ConnectSmsAccountRequest request, CancellationToken ct)
    {
        RequireSupervisor();
        await connectValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await sms.ConnectAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    [HttpDelete("accounts/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Disconnect(string id, CancellationToken ct)
    {
        RequireSupervisor();
        await sms.DisconnectAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct);
        return NoContent();
    }

    private void RequireSupervisor()
    {
        if (currentUser.Role is not (Role.Owner or Role.Admin))
        {
            throw new ForbiddenException("Only an Owner or Admin can manage SMS gateways");
        }
    }
}
