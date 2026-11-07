using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Internal CRM-user <-> CRM-user calls. The call itself is set up over the SignalR hub (CallInvite, CallAccept, ...); these
// endpoints give the client its ICE servers and the history. Available to every signed-in user of the company.
[ApiController]
[Route("calls")]
[Authorize]
public class CallsController(ICallHistoryService calls, ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("history")]
    [ProducesResponseType<CallHistoryPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> History([FromQuery] string? withUserId, [FromQuery] string? before, [FromQuery] int limit = 50, CancellationToken ct = default) =>
        Ok(await calls.ListAsync(currentUser.CompanyId!, currentUser.UserId!, withUserId, before, limit, ct));

    // STUN + time-limited TURN credentials (coturn REST auth). Fetch right before a call; they live for `ttlSeconds`.
    [HttpGet("ice-servers")]
    [ProducesResponseType<IceServersDto>(StatusCodes.Status200OK)]
    public IActionResult IceServers() => Ok(calls.GetIceServers(currentUser.UserId!));
}
