using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

// Publishes chat events for changes that did NOT come from a CRM user's request - inbound webhooks (a customer
// edited / reacted / pressed a button) and background jobs (profile refreshed). Those run without a tenant
// context, so everything is loaded with IgnoreQueryFilters + an explicit CompanyId, and the audience is derived
// exactly like the request-time path: unlinked conversation = Owner/Admin, else the contact's branch.
//
// Payloads are user-neutral (reactedByMe is always false; clients derive it from reaction userIds).
// A failed publish is logged and swallowed - the data change has already been committed.
public interface IChatEventPublisher
{
    // name: MessageCreated | MessageUpdated | MessageDeleted
    Task MessageAsync(string name, string companyId, string messageId, CancellationToken cancellationToken = default);

    Task ReactionsAsync(string companyId, string messageId, CancellationToken cancellationToken = default);

    // name: ConversationUpdated | ContactProfileUpdated | UnreadCountsChanged ...
    // previousAssigneeId: the user the chat was just taken from - told too, so their list drops it.
    Task ConversationAsync(string name, string companyId, string conversationId, object payload, CancellationToken cancellationToken = default, string? previousAssigneeId = null);

    // The other party's name / avatar / badge changed (profile refresh): event ContactProfileUpdated.
    Task ProfileUpdatedAsync(string companyId, string conversationId, CancellationToken cancellationToken = default);

    // The conversation was deleted (already gone from the database, so the caller passes what it loaded):
    // event ConversationDeleted { conversationId }, to the same audience that could see it.
    Task ConversationDeletedAsync(Conversation conversation, Contact? contact, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public class ChatEventPublisher(IAppDbContext db, IFileStorageService storage, IRealtimeNotifier notifier, ILogger<ChatEventPublisher> logger) : IChatEventPublisher
{
    public async Task MessageAsync(string name, string companyId, string messageId, CancellationToken cancellationToken = default)
    {
        try
        {
            var message = await db.Communications.IgnoreQueryFilters().AsNoTracking()
                .Include(m => m.Attachments).Include(m => m.Reactions).Include(m => m.SenderUser)
                .AsSplitQuery()
                .FirstOrDefaultAsync(m => m.Id == messageId && m.CompanyId == companyId, cancellationToken);
            if (message?.ConversationId is null)
            {
                return;
            }

            var (conversation, contact) = await LoadAsync(companyId, message.ConversationId, cancellationToken);
            if (conversation is null)
            {
                return;
            }

            var replies = new Dictionary<string, Communication>();
            if (message.ReplyToCommunicationId is not null)
            {
                var original = await db.Communications.IgnoreQueryFilters().AsNoTracking().Include(m => m.Attachments).Include(m => m.SenderUser)
                    .FirstOrDefaultAsync(m => m.Id == message.ReplyToCommunicationId && m.CompanyId == companyId, cancellationToken);
                if (original is not null)
                {
                    replies[original.Id] = original;
                }
            }

            var dto = ConversationsService.MapMessage(message, string.Empty, ConversationsService.DisplayName(conversation, contact), replies, storage);
            await PublishAsync(conversation, contact, name, dto, cancellationToken);

            if (name == "MessageCreated")
            {
                await PublishAsync(conversation, contact, "ConversationUpdated", ConversationsService.ToUpdateDto(conversation, contact, conversation.LastMessageId == message.Id ? message : null, storage), cancellationToken);
                if (message.Direction == Domain.Enums.CommunicationDirection.Inbound)
                {
                    // Personal counters differ per user: tell clients to refresh (GET /conversations/unread-counts).
                    await PublishAsync(conversation, contact, "UnreadCountsChanged", new { conversationId = conversation.Id, channel = conversation.Channel.ToString() }, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing {Event} for message {MessageId} failed", name, messageId);
        }
    }

    public async Task ReactionsAsync(string companyId, string messageId, CancellationToken cancellationToken = default)
    {
        try
        {
            var message = await db.Communications.IgnoreQueryFilters().AsNoTracking().Include(m => m.Reactions)
                .FirstOrDefaultAsync(m => m.Id == messageId && m.CompanyId == companyId, cancellationToken);
            if (message?.ConversationId is null)
            {
                return;
            }

            var (conversation, contact) = await LoadAsync(companyId, message.ConversationId, cancellationToken);
            if (conversation is null)
            {
                return;
            }

            var reactions = message.Reactions.GroupBy(r => r.Emoji).OrderBy(g => g.Min(r => r.CreatedAt))
                .Select(g => new BusinessOS.Application.ViewModels.Communications.MessageReactionDto(
                    g.Key, g.Count(), false, g.Where(r => r.UserId != null).Select(r => r.UserId!).ToList())).ToList();
            await PublishAsync(conversation, contact, "ReactionChanged", new { conversationId = conversation.Id, messageId, reactions }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing ReactionChanged for message {MessageId} failed", messageId);
        }
    }

    public async Task ConversationAsync(string name, string companyId, string conversationId, object payload, CancellationToken cancellationToken = default, string? previousAssigneeId = null)
    {
        try
        {
            var (conversation, contact) = await LoadAsync(companyId, conversationId, cancellationToken);
            if (conversation is not null)
            {
                await PublishAsync(conversation, contact, name, payload, cancellationToken);
                if (previousAssigneeId is not null)
                {
                    await notifier.PublishToUserAsync(companyId, previousAssigneeId, name, payload, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing {Event} for conversation {ConversationId} failed", name, conversationId);
        }
    }

    public async Task ProfileUpdatedAsync(string companyId, string conversationId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (conversation, contact) = await LoadAsync(companyId, conversationId, cancellationToken);
            if (conversation is null)
            {
                return;
            }

            var last = conversation.LastMessageId is null ? null : await db.Communications.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(m => m.Id == conversation.LastMessageId && m.CompanyId == companyId, cancellationToken);
            await PublishAsync(conversation, contact, "ContactProfileUpdated", ConversationsService.ToUpdateDto(conversation, contact, last, storage), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing ContactProfileUpdated for conversation {ConversationId} failed", conversationId);
        }
    }

    public async Task ConversationDeletedAsync(Conversation conversation, Contact? contact, CancellationToken cancellationToken = default)
    {
        try
        {
            await PublishAsync(conversation, contact, "ConversationDeleted", new { conversationId = conversation.Id }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing ConversationDeleted for conversation {ConversationId} failed", conversation.Id);
        }
    }

    private async Task<(Conversation? Conversation, Contact? Contact)> LoadAsync(string companyId, string conversationId, CancellationToken cancellationToken)
    {
        var conversation = await db.Conversations.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken);
        if (conversation?.ContactId is null)
        {
            return (conversation, null);
        }

        var contact = await db.Contacts.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
        return (conversation, contact);
    }

    private Task PublishAsync(Conversation conversation, Contact? contact, string name, object payload, CancellationToken cancellationToken) =>
        notifier.PublishAsync(new ChatEvent(conversation.CompanyId, conversation.Id, contact?.BranchId, conversation.ContactId is null, name, payload, conversation.AssignedUserId), cancellationToken);
}
