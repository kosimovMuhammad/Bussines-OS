using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Actions on a single message (or a selection). Every response that changes a message carries `providerSync`
// so the UI can tell "done everywhere" from "done in the CRM only" - see MessageActionsService.
[ApiController]
[Route("messages")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class MessagesController(
    IMessageActionsService actions,
    ICurrentUserContext currentUser,
    IValidator<EditMessageRequest> editValidator,
    IValidator<ReactRequest> reactValidator,
    IValidator<ReportMessageRequest> reportValidator) : ControllerBase
{
    [HttpPatch("{id}")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Edit(string id, EditMessageRequest request, CancellationToken ct)
    {
        await editValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await actions.EditAsync(currentUser.ToChatActor(), id, request.Text, ct));
    }

    // scope=local (delete for me, default) | everyone
    [HttpDelete("{id}")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Delete(string id, [FromQuery] string scope = "local", CancellationToken ct = default) =>
        Ok(await actions.DeleteAsync(currentUser.ToChatActor(), id, scope, ct));

    [HttpPost("bulk-delete")]
    [ProducesResponseType<BulkDeleteResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkDelete(BulkDeleteMessagesRequest request, CancellationToken ct) =>
        Ok(await actions.BulkDeleteAsync(currentUser.ToChatActor(), request.Ids, request.Scope, ct));

    [HttpPost("{id}/pin")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Pin(string id, CancellationToken ct) =>
        Ok(await actions.PinAsync(currentUser.ToChatActor(), id, true, ct));

    [HttpDelete("{id}/pin")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Unpin(string id, CancellationToken ct) =>
        Ok(await actions.PinAsync(currentUser.ToChatActor(), id, false, ct));

    [HttpPost("{id}/forward")]
    [ProducesResponseType<ForwardResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Forward(string id, ForwardMessageRequest request, CancellationToken ct) =>
        Ok(await actions.ForwardAsync(currentUser.ToChatActor(), [id], request.TargetConversationIds, ct));

    // Multi-select: several messages into several conversations (messages keep their original order).
    [HttpPost("forward")]
    [ProducesResponseType<ForwardResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkForward(BulkForwardRequest request, CancellationToken ct) =>
        Ok(await actions.ForwardAsync(currentUser.ToChatActor(), request.MessageIds, request.TargetConversationIds, ct));

    [HttpPost("{id}/reactions")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> React(string id, ReactRequest request, CancellationToken ct)
    {
        await reactValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await actions.ReactAsync(currentUser.ToChatActor(), id, request.Emoji, ct));
    }

    // DELETE /messages/{id}/reactions?emoji=... (omit emoji to remove the caller's reaction whatever it is)
    [HttpDelete("{id}/reactions")]
    [ProducesResponseType<MessageActionResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Unreact(string id, [FromQuery] string? emoji, CancellationToken ct) =>
        Ok(await actions.UnreactAsync(currentUser.ToChatActor(), id, emoji, ct));

    [HttpPost("{id}/report")]
    [ProducesResponseType<MessageReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Report(string id, ReportMessageRequest request, CancellationToken ct)
    {
        await reportValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await actions.ReportAsync(currentUser.ToChatActor(), id, request, ct));
    }
}
