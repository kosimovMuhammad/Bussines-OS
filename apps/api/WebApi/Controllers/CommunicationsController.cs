using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Enums;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("communications")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class CommunicationsController(
    ICommunicationsService communicationsService,
    IMessageActionsService actions,
    ICurrentUserContext currentUser,
    IValidator<CreateNoteRequest> createNoteValidator,
    IGifProvider gifs,
    IAudioTranscoder audioTranscoder) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CommunicationDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryCommunicationsRequest query, CancellationToken ct) =>
        Ok(await communicationsService.ListAsync(currentUser.CompanyId!, query, ct));

    [HttpPost("notes")]
    [ProducesResponseType<CommunicationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateNote(CreateNoteRequest request, CancellationToken ct)
    {
        await createNoteValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await communicationsService.CreateNoteAsync(currentUser.CompanyId!, request, ct));
    }

    // What this channel's API allows (edit/delete for the customer, reactions, voice, stickers, ...). Drives which
    // actions the UI offers.
    [HttpGet("channels/{channel}/capabilities")]
    [ProducesResponseType<ChannelCapabilitiesDto>(StatusCodes.Status200OK)]
    public IActionResult Capabilities(CommunicationChannel channel)
    {
        return Ok(ChannelCapabilities.Effective(channel, gifs.IsConfigured, audioTranscoder.IsAvailable)); // canSendGif=false without GIPHY_API_KEY, canSendVoice=false without ffmpeg
    }

    // Owner/Admin: customer messages that staff reported.
    [HttpGet("reports")]
    [ProducesResponseType<IReadOnlyList<MessageReportDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Reports([FromQuery] QueryReportsRequest query, CancellationToken ct) =>
        Ok(await actions.ListReportsAsync(currentUser.ToChatActor(), query, ct));

    [HttpPost("reports/{id}/resolve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ResolveReport(string id, CancellationToken ct)
    {
        await actions.ResolveReportAsync(currentUser.ToChatActor(), id, ct);
        return NoContent();
    }
}
