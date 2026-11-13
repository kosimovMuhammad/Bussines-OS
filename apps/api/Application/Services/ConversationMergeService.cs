using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public interface IConversationMergeService
{
    Task<ConversationMergeResultDto> MergeAsync(string companyId, string userId, Role role, string sourceId, string targetId, CancellationToken cancellationToken = default);

    // The system folding a placeholder thread ('legacy:{contactId}') into the real chat of the SAME contact on the
    // same channel and account - no role check (no user asked for it), same transaction and rules as MergeAsync.
    Task<ConversationMergeResultDto> MergeDuplicateAsync(string companyId, string userId, string sourceId, string targetId, CancellationToken cancellationToken = default);
}

// Folds a duplicate thread (same customer, same channel) into the surviving one. Everything that points at the
// source conversation is re-pointed in ONE transaction; the source is archived and emptied, never deleted.
//
// Order is preserved because messages keep their Timestamp (history is sorted by (Timestamp, Id)).
// Unread: a user's read marker is a single message id, so when a user has a marker on both threads the EARLIER one
// wins - it can bring back a few already-read messages but can never hide an unread one.
public class ConversationMergeService(
    IAppDbContext db,
    IConversationsService conversations,
    IFileStorageService storage,
    IChatEventPublisher? events = null) : IConversationMergeService
{
    public async Task<ConversationMergeResultDto> MergeAsync(string companyId, string userId, Role role, string sourceId, string targetId, CancellationToken cancellationToken = default)
    {
        if (role is not (Role.Owner or Role.Admin))
        {
            throw new ForbiddenException("Only an Owner or Admin can merge conversations");
        }

        return await MergeCoreAsync(companyId, userId, sourceId, targetId, cancellationToken);
    }

    public Task<ConversationMergeResultDto> MergeDuplicateAsync(string companyId, string userId, string sourceId, string targetId, CancellationToken cancellationToken = default) =>
        MergeCoreAsync(companyId, userId, sourceId, targetId, cancellationToken);

    private async Task<ConversationMergeResultDto> MergeCoreAsync(string companyId, string userId, string sourceId, string targetId, CancellationToken cancellationToken)
    {
        if (string.Equals(sourceId, targetId, StringComparison.Ordinal))
        {
            throw new BadRequestException("A conversation cannot be merged into itself");
        }

        // Both go through the conversation query filter: another company's (or an invisible) thread is a 404.
        var source = await db.Conversations.SingleOrDefaultAsync(c => c.Id == sourceId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Conversation not found");
        var target = await db.Conversations.SingleOrDefaultAsync(c => c.Id == targetId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Target conversation not found");

        if (source.Channel != target.Channel)
        {
            throw new CodedAppException("merge_channel_mismatch", "Conversations on different channels cannot be merged.", 422);
        }

        if (source.ContactId is not null && target.ContactId is not null && source.ContactId != target.ContactId)
        {
            throw new CodedAppException("merge_contact_mismatch", "The conversations are linked to different contacts. Link them to the same contact first.", 422);
        }

        var contactId = target.ContactId ?? source.ContactId;

        // Telegram message ids repeat only across chats: a clash means the same provider message is in both threads.
        var clashes = await db.Communications.IgnoreQueryFilters().CountAsync(s =>
            s.CompanyId == companyId && s.ConversationId == sourceId && s.ProviderMessageId != null
            && db.Communications.IgnoreQueryFilters().Any(t => t.CompanyId == companyId && t.ConversationId == targetId && t.Channel == s.Channel && t.ProviderMessageId == s.ProviderMessageId),
            cancellationToken);
        if (clashes > 0)
        {
            throw new ConflictException($"{clashes} message(s) exist in both conversations with the same provider message id; nothing was merged.");
        }

        int movedMessages, movedReports, movedPending, mergedStates;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            mergedStates = await MergeReadStatesAsync(companyId, sourceId, targetId, cancellationToken);

            movedMessages = await db.Communications.IgnoreQueryFilters()
                .Where(m => m.CompanyId == companyId && m.ConversationId == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ConversationId, targetId).SetProperty(m => m.ContactId, contactId), cancellationToken);
            movedReports = await db.MessageReports.IgnoreQueryFilters()
                .Where(r => r.CompanyId == companyId && r.ConversationId == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConversationId, targetId), cancellationToken);
            movedPending = await db.PendingAttachments.IgnoreQueryFilters()
                .Where(p => p.CompanyId == companyId && p.ConversationId == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ConversationId, targetId), cancellationToken);
            await db.TelegramChatLinks.IgnoreQueryFilters()
                .Where(l => l.CompanyId == companyId && l.ConversationId == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ConversationId, targetId), cancellationToken);
            await db.InstagramConversationLinks.IgnoreQueryFilters()
                .Where(l => l.CompanyId == companyId && l.ConversationId == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ConversationId, targetId), cancellationToken);

            // Target keeps what it has and only fills gaps from the source; a block must never be lost by merging.
            target.ContactId = contactId;
            target.AssignedUserId ??= source.AssignedUserId;
            target.ExternalDisplayName ??= source.ExternalDisplayName;
            target.ExternalUsername ??= source.ExternalUsername;
            target.AvatarStorageKey ??= source.AvatarStorageKey;
            target.IsVerified |= source.IsVerified;
            if (source.IsBlocked && !target.IsBlocked)
            {
                target.IsBlocked = true;
                target.BlockedAt = source.BlockedAt;
                target.BlockedByUserId = source.BlockedByUserId;
            }

            await RecomputeLastMessageAsync(companyId, target, cancellationToken);

            // Emptied and hidden, not deleted.
            source.IsArchived = true;
            source.LastMessageId = null;
            source.LastMessageAt = null;
            source.LastMessagePreview = null;

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await PublishAsync(companyId, source, cancellationToken);
        await PublishAsync(companyId, target, cancellationToken);

        var dto = await conversations.GetAsync(companyId, userId, targetId, cancellationToken);
        return new ConversationMergeResultDto(dto, sourceId, movedMessages, movedReports, movedPending, mergedStates);
    }

    // Per user: only-source state moves to the target; both -> earlier marker wins (a null marker means "all unread").
    private async Task<int> MergeReadStatesAsync(string companyId, string sourceId, string targetId, CancellationToken cancellationToken)
    {
        var states = await db.ConversationReadStates
            .Where(r => r.CompanyId == companyId && (r.ConversationId == sourceId || r.ConversationId == targetId))
            .ToListAsync(cancellationToken);
        var sourceStates = states.Where(r => r.ConversationId == sourceId).ToList();
        if (sourceStates.Count == 0)
        {
            return 0;
        }

        var markerIds = states.Where(r => r.LastReadMessageId != null).Select(r => r.LastReadMessageId!).Distinct().ToList();
        var markers = (await db.Communications.IgnoreQueryFilters().Where(m => markerIds.Contains(m.Id)).Select(m => new { m.Id, m.Timestamp }).ToListAsync(cancellationToken))
            .ToDictionary(m => m.Id, m => m.Timestamp);

        bool Earlier(string a, string b)
        {
            var ta = markers.GetValueOrDefault(a);
            var tb = markers.GetValueOrDefault(b);
            return ta != tb ? ta < tb : string.CompareOrdinal(a, b) < 0;
        }

        foreach (var s in sourceStates)
        {
            var existing = states.FirstOrDefault(r => r.ConversationId == targetId && r.UserId == s.UserId);
            if (existing is null)
            {
                // The key includes the conversation, so "moving" a state means a new row.
                db.ConversationReadStates.Add(new ConversationReadState
                {
                    ConversationId = targetId, UserId = s.UserId, CompanyId = companyId,
                    LastReadMessageId = s.LastReadMessageId, LastReadAt = s.LastReadAt,
                });
            }
            else
            {
                existing.LastReadMessageId = existing.LastReadMessageId is null || s.LastReadMessageId is null
                    ? null
                    : Earlier(s.LastReadMessageId, existing.LastReadMessageId) ? s.LastReadMessageId : existing.LastReadMessageId;
                existing.LastReadAt = existing.LastReadAt > s.LastReadAt ? existing.LastReadAt : s.LastReadAt;
            }

            db.ConversationReadStates.Remove(s);
        }

        return sourceStates.Count;
    }

    private async Task RecomputeLastMessageAsync(string companyId, Conversation target, CancellationToken cancellationToken)
    {
        var last = await db.Communications.IgnoreQueryFilters().Include(m => m.Attachments)
            .Where(m => m.CompanyId == companyId && m.ConversationId == target.Id)
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
            .FirstOrDefaultAsync(cancellationToken);
        target.LastMessageId = last?.Id;
        target.LastMessageAt = last?.Timestamp;
        target.LastMessagePreview = last is null ? null : InboundMessagePreview.For(last);
    }

    private async Task PublishAsync(string companyId, Conversation conversation, CancellationToken cancellationToken)
    {
        if (events is null)
        {
            return;
        }

        try
        {
            var contact = conversation.ContactId is null ? null : await db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
            var last = conversation.LastMessageId is null ? null : await db.Communications.FirstOrDefaultAsync(m => m.Id == conversation.LastMessageId && m.CompanyId == companyId, cancellationToken);
            await events.ConversationAsync("ConversationUpdated", companyId, conversation.Id, ConversationsService.ToUpdateDto(conversation, contact, last, storage), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // realtime is best effort: the merge is already committed
        }
    }
}
