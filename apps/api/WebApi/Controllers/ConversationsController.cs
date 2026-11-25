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

[ApiController]
[Route("conversations")]
[Authorize]
[RequireModule(ModuleName.Communications)]
public class ConversationsController(
    IConversationsService conversations,
    IMessageActionsService actions,
    IConversationContactLinker linker,
    IConversationMergeService merger,
    IPresenceService presence,
    IValidator<LinkConversationContactRequest> linkValidator,
    IValidator<CreateConversationContactRequest> createContactValidator,
    ICurrentUserContext currentUser,
    IValidator<UpdateConversationRequest> updateValidator,
    IValidator<SendMessageRequest> sendValidator,
    IValidator<BulkDeleteConversationsRequest> bulkDeleteValidator,
    IProfileRefreshService profiles) : ControllerBase
{
    // Fetches the customer's Telegram / Instagram profile (name, photo) again now, e.g. after they set a photo.
    // Only for a chat the caller can see; returns the chat with the fresh profile.
    [HttpPost("{id}/refresh-profile")]
    [ProducesResponseType<ConversationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RefreshProfile(string id, CancellationToken ct)
    {
        await conversations.GetAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct);
        await profiles.RefreshNowAsync(currentUser.CompanyId!, id, ct);
        return Ok(await conversations.GetAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct));
    }

    // Deletes the chat and all its messages from the CRM for everyone (communications.delete; agents never
    // have it by default). The customer's app keeps its copy. 404 when the chat is not visible to the caller.
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        await conversations.DeleteAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct);
        return NoContent();
    }

    // Same as DELETE /conversations/{id} for up to 100 chats; ids that are missing or not visible come back in "failed".
    [HttpPost("bulk-delete")]
    [RequireAction(PermissionAction.Delete)]
    [ProducesResponseType<BulkDeleteConversationsResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkDelete(BulkDeleteConversationsRequest request, CancellationToken ct)
    {
        await bulkDeleteValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await conversations.BulkDeleteAsync(currentUser.CompanyId!, currentUser.UserId!, request.Ids, ct));
    }

    [HttpGet]
    [ProducesResponseType<ConversationPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryConversationsRequest query, CancellationToken ct) =>
        Ok(await conversations.ListAsync(currentUser.CompanyId!, currentUser.UserId!, query, ct));

    // Start (or reopen) a thread with a contact on Sms / Whatsapp / Email / ManualNote.
    [HttpPost]
    [ProducesResponseType<ConversationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Open(OpenConversationRequest request, CancellationToken ct) =>
        Ok(await conversations.OpenAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));

    // Per-channel unread badges for the tabs. Declared before {id} so "unread-counts" is not read as an id.
    [HttpGet("unread-counts")]
    [ProducesResponseType<UnreadCountsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UnreadCounts(CancellationToken ct) =>
        Ok(await conversations.GetUnreadCountsAsync(currentUser.CompanyId!, currentUser.UserId!, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<ConversationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await conversations.GetAsync(currentUser.CompanyId!, currentUser.UserId!, id, ct));

    // Chat header subtitle. Customer presence is not exposed by any channel provider: supported=false, isOnline=false,
    // lastSeenAt=null (show the channel name); lastActivityAt is the customer's last inbound message.
    [HttpGet("{id}/presence")]
    [ProducesResponseType<ConversationPresenceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Presence(string id, CancellationToken ct) =>
        Ok(await presence.GetConversationAsync(currentUser.CompanyId!, id, ct));

    // before = older page, after = newer page, around = window centred on one message (jump to a pinned / replied / searched message).
    [HttpGet("{id}/messages")]
    [ProducesResponseType<MessagePageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Messages(string id, [FromQuery] string? before, [FromQuery] string? around, [FromQuery] string? after, [FromQuery] int limit = 50, CancellationToken ct = default) =>
        Ok(await conversations.ListMessagesAsync(currentUser.CompanyId!, currentUser.UserId!, id, before, limit, around, after, ct));

    // Search inside ONE conversation (newest first). Each hit carries jumpTo = the value for ?around= above.
    [HttpGet("{id}/messages/search")]
    [ProducesResponseType<MessageSearchPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SearchMessages(string id, [FromQuery] string? q, [FromQuery] string? cursor, [FromQuery] int limit = 20, CancellationToken ct = default) =>
        Ok(await conversations.SearchMessagesAsync(currentUser.CompanyId!, currentUser.UserId!, id, q ?? string.Empty, cursor, limit, ct));

    // Unified send for every channel (text, reply, template, Telegram buttons; attachments arrive with Part E).
    [HttpPost("{id}/messages")]
    [ProducesResponseType<MessageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Send(string id, SendMessageRequest request, CancellationToken ct)
    {
        await sendValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await actions.SendAsync(currentUser.ToChatActor(), id, request, ct));
    }

    [HttpGet("{id}/pinned")]
    [ProducesResponseType<IReadOnlyList<MessageDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Pinned(string id, CancellationToken ct) =>
        Ok(await actions.ListPinnedAsync(currentUser.ToChatActor(), id, ct));

    [HttpPost("{id}/read")]
    [ProducesResponseType<ConversationReadResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MarkRead(string id, [FromBody] MarkConversationReadRequest? request, CancellationToken ct) =>
        Ok(await conversations.MarkReadAsync(currentUser.CompanyId!, currentUser.UserId!, id, request ?? new MarkConversationReadRequest(), ct));

    [HttpPatch("{id}")]
    [ProducesResponseType<ConversationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateConversationRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await conversations.UpdateAsync(currentUser.CompanyId!, currentUser.UserId!, id, request, currentUser.Role ?? Domain.Enums.Role.ReadOnly, ct));
    }

    // Link this conversation (any channel) to an existing contact. Re-linking to another contact is allowed.
    [HttpPost("{id}/link-contact")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<ConversationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> LinkContact(string id, LinkConversationContactRequest request, CancellationToken ct)
    {
        await linkValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await linker.LinkAsync(currentUser.CompanyId!, currentUser.UserId!, id, request.ContactId, ct));
    }

    // Owner/Admin only. Moves every message (order kept), report, pending upload, chat link and read state of the
    // duplicate {id} into {targetId}, recomputes the target's last message / unread state, then ARCHIVES {id} (no hard delete).
    // Same company and same channel only; errors: 404 unknown, 422 merge_channel_mismatch / merge_contact_mismatch, 409 duplicate provider ids.
    [HttpPost("{id}/merge-into/{targetId}")]
    [ProducesResponseType<ConversationMergeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> MergeInto(string id, string targetId, CancellationToken ct) =>
        Ok(await merger.MergeAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role ?? Domain.Enums.Role.ReadOnly, id, targetId, ct));

    // Create a contact from the conversation's customer and link the conversation to it in one call.
    [HttpPost("{id}/create-contact")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<ConversationContactDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateContact(string id, CreateConversationContactRequest request, CancellationToken ct)
    {
        await createContactValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await linker.CreateAndLinkAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role ?? Domain.Enums.Role.ReadOnly, currentUser.BranchId, id, request, ct));
    }
}
