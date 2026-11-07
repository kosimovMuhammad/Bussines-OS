using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Online / last seen of the company's CRM users. Live changes arrive over SignalR as the PresenceChanged event;
// these endpoints give the initial state (and a fallback after a reconnect).
[ApiController]
[Route("presence")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class PresenceController(IPresenceService presence, ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("users")]
    [ProducesResponseType<IReadOnlyList<UserPresenceDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Users(CancellationToken ct) =>
        Ok(await presence.ListUsersAsync(currentUser.CompanyId!, ct));

    [HttpGet("users/{id}")]
    [ProducesResponseType<UserPresenceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetUser(string id, CancellationToken ct) =>
        Ok(await presence.GetUserAsync(currentUser.CompanyId!, id, ct));
}
