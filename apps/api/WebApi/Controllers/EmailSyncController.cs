using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Enums;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("email/sync")]
[Authorize]
[RequireModule(ModuleName.Email)]
public class EmailSyncController(IEmailSyncService sync, ICurrentUserContext currentUser) : ControllerBase
{
    // Health of the inbound sync per connected mailbox: { connectionId, provider, syncedAt, error: null | reconnect_required | provider_unavailable | rate_limited | provider_error }.
    [HttpGet("status")]
    [ProducesResponseType<IReadOnlyList<EmailSyncConnectionStatusDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken ct) =>
        Ok(await sync.GetStatusAsync(currentUser.CompanyId!, ct));

    // Pull new mail right now (Owner/Admin). The background job does the same every 2 minutes when EMAIL_SYNC_ENABLED=true.
    [HttpPost]
    [ProducesResponseType<EmailSyncResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Run(CancellationToken ct)
    {
        if (currentUser.Role is not (Role.Owner or Role.Admin))
        {
            throw new ForbiddenException("Only an Owner or Admin can run the email sync");
        }

        return Ok(await sync.SyncCompanyAsync(currentUser.CompanyId!, ct));
    }
}
