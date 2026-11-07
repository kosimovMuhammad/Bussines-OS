using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Enums;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Internal CRM-user <-> CRM-user calls. The call itself is set up over the SignalR hub (CallInvite, CallAccept, ...); these
// endpoints give the client its ICE servers and the history. Gated like the rest of the chat (communications.read, which
// every role has); without a [RequireModule] the permission filter fails closed and nobody could read them.
[ApiController]
[Route("calls")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class CallsController(ICallHistoryService calls, ICurrentUserContext currentUser) : ControllerBase
{
    // Default: the caller's own calls (participant). all=true: every call of the company, Owner/Admin only.
    [HttpGet("history")]
    [ProducesResponseType<CallHistoryPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> History([FromQuery] string? withUserId, [FromQuery] string? before, [FromQuery] int limit = 50, [FromQuery] bool all = false, CancellationToken ct = default)
    {
        if (all && currentUser.Role is not (Role.Owner or Role.Admin))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { statusCode = 403, message = "Only Owner or Admin can list every call of the company", error = "Forbidden" });
        }

        return Ok(await calls.ListAsync(currentUser.CompanyId!, currentUser.UserId!, withUserId, before, limit, ct, all));
    }

    // STUN + time-limited TURN credentials (coturn REST auth). Fetch right before a call; they live for `ttlSeconds`.
    [HttpGet("ice-servers")]
    [ProducesResponseType<IceServersDto>(StatusCodes.Status200OK)]
    public IActionResult IceServers() => Ok(calls.GetIceServers(currentUser.UserId!));
}
