using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.WebApi.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// GIF picker backend (GIPHY, proxied so the key stays server-side). 422 gifs_not_configured when GIPHY_API_KEY is not set -
// GET /communications/channels/{channel}/capabilities then reports canSendGif=false. Send a picked GIF with
// POST /conversations/{id}/messages { gifUrl: item.mp4Url }.
[ApiController]
[Route("gifs")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class GifsController(IGifProvider gifs) : ControllerBase
{
    [HttpGet("search")]
    [ProducesResponseType<GifPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int limit = 24, [FromQuery] string? pos = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            throw new BadRequestException("Query parameter 'q' is required");
        }

        return Ok(await gifs.SearchAsync(q.Trim(), Math.Clamp(limit, 1, 50), Offset(pos), ct));
    }

    [HttpGet("trending")]
    [ProducesResponseType<GifPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Trending([FromQuery] int limit = 24, [FromQuery] string? pos = null, CancellationToken ct = default) =>
        Ok(await gifs.TrendingAsync(Math.Clamp(limit, 1, 50), Offset(pos), ct));

    private static int Offset(string? pos) => int.TryParse(pos, out var n) && n is >= 0 and <= 4999 ? n : 0;
}
