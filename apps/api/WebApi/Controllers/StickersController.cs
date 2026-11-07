using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("stickers")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class StickersController(IStickersService stickers) : ControllerBase
{
    // Built-in sticker packs for the picker. Send one with POST /conversations/{id}/messages { stickerId }.
    [HttpGet("packs")]
    [ProducesResponseType<IReadOnlyList<StickerPackDto>>(StatusCodes.Status200OK)]
    public IActionResult Packs() => Ok(stickers.GetPacks());
}
