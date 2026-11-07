using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Whether a conversation still has a real channel link to talk through. Conversations created by the backfill from
// pre-conversation data can carry a 'legacy:{contactId}' thread without any chat/recipient behind it; those are read-only
// (ConversationDto.CanSend = false) and a send attempt gets a coded 422 instead of an exception.
public static class ConversationSendability
{
    public const string ReadOnlyCode = "conversation_read_only";

    public const string NoTelegramChat = "no_telegram_chat";
    public const string NoPhoneNumber = "no_phone_number";
    public const string NoInstagramRecipient = "no_instagram_recipient";
    public const string NoEmailAddress = "no_email_address";

    public static bool IsLegacyThread(string thread) => thread.StartsWith("legacy:", StringComparison.Ordinal);

    public static CodedAppException ReadOnly(string reason) => new(ReadOnlyCode, reason switch
    {
        NoTelegramChat => "This conversation is not linked to a Telegram chat, so it is read-only.",
        NoPhoneNumber => "This conversation has no phone number to send to, so it is read-only.",
        NoInstagramRecipient => "This conversation is not linked to an Instagram recipient, so it is read-only.",
        NoEmailAddress => "This conversation has no email address to send to, so it is read-only.",
        _ => "This conversation is read-only.",
    }, 422);

    // The Telegram chat a conversation talks to, or null when it has none:
    //  1. the chat link that points at this conversation;
    //  2. a numeric thread id (the chat id itself);
    //  3. a legacy thread: the contact's single chat on the same bot (a duplicate thread of a chat that has its own conversation).
    public static TelegramChatLink? ResolveTelegramLink(Conversation conversation, IReadOnlyCollection<TelegramChatLink> links, out long? chatId)
    {
        var own = links.FirstOrDefault(l => l.ConversationId == conversation.Id);
        if (own is not null)
        {
            chatId = own.ChatId;
            return own;
        }

        if (long.TryParse(conversation.ExternalThreadId, out var parsed))
        {
            chatId = parsed;
            return null;
        }

        if (IsLegacyThread(conversation.ExternalThreadId) && conversation.ContactId is not null)
        {
            var sameBot = links.Where(l => l.ContactId == conversation.ContactId
                    && (l.TelegramAccountId == conversation.ChannelAccountId || string.IsNullOrEmpty(l.TelegramAccountId) || l.TelegramAccountId == "legacy"))
                .ToList();
            if (sameBot.Select(l => l.ChatId).Distinct().Count() == 1)
            {
                var link = sameBot.OrderByDescending(l => l.TelegramAccountId == conversation.ChannelAccountId).First();
                chatId = link.ChatId;
                return link;
            }
        }

        chatId = null;
        return null;
    }

    public static Task<List<TelegramChatLink>> LoadTelegramLinksAsync(IAppDbContext db, string companyId, string conversationId, string? contactId, CancellationToken cancellationToken) =>
        db.TelegramChatLinks.IgnoreQueryFilters()
            .Where(l => l.CompanyId == companyId && (l.ConversationId == conversationId || (contactId != null && l.ContactId == contactId)))
            .ToListAsync(cancellationToken);

    // Reason code per read-only conversation (sendable ones are absent). rows need Contact loaded for the phone/email checks.
    public static async Task<Dictionary<string, string>> ReadOnlyReasonsAsync(IAppDbContext db, string companyId, IReadOnlyCollection<Conversation> rows, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>();

        var telegram = rows.Where(c => c.Channel == CommunicationChannel.Telegram && !long.TryParse(c.ExternalThreadId, out _)).ToList();
        if (telegram.Count > 0)
        {
            var ids = telegram.Select(c => c.Id).ToList();
            var contactIds = telegram.Where(c => c.ContactId != null).Select(c => c.ContactId!).Distinct().ToList();
            var links = await db.TelegramChatLinks.IgnoreQueryFilters()
                .Where(l => l.CompanyId == companyId && ((l.ConversationId != null && ids.Contains(l.ConversationId)) || (l.ContactId != null && contactIds.Contains(l.ContactId))))
                .ToListAsync(cancellationToken);
            foreach (var c in telegram)
            {
                ResolveTelegramLink(c, links, out var chatId);
                if (chatId is null)
                {
                    result[c.Id] = NoTelegramChat;
                }
            }
        }

        var instagram = rows.Where(c => c.Channel == CommunicationChannel.Instagram && IsLegacyThread(c.ExternalThreadId)).Select(c => c.Id).ToList();
        if (instagram.Count > 0)
        {
            var linked = (await db.InstagramConversationLinks.IgnoreQueryFilters()
                    .Where(l => l.CompanyId == companyId && l.ConversationId != null && instagram.Contains(l.ConversationId))
                    .Select(l => l.ConversationId!).ToListAsync(cancellationToken)).ToHashSet();
            foreach (var id in instagram.Where(id => !linked.Contains(id)))
            {
                result[id] = NoInstagramRecipient;
            }
        }

        foreach (var c in rows)
        {
            if (c.Channel is CommunicationChannel.Whatsapp or CommunicationChannel.Sms && IsLegacyThread(c.ExternalThreadId) && string.IsNullOrWhiteSpace(c.Contact?.Phone))
            {
                result[c.Id] = NoPhoneNumber;
            }
            else if (c.Channel == CommunicationChannel.Email && string.IsNullOrWhiteSpace(c.Contact?.Email) && !c.ExternalThreadId.Contains('@'))
            {
                result[c.Id] = NoEmailAddress;
            }
        }

        return result;
    }

    public static async Task EnsureSendableAsync(IAppDbContext db, Conversation conversation, Contact? contact, CancellationToken cancellationToken)
    {
        if (conversation.Contact is null && contact is not null)
        {
            conversation.Contact = contact;
        }

        var reasons = await ReadOnlyReasonsAsync(db, conversation.CompanyId, [conversation], cancellationToken);
        if (reasons.TryGetValue(conversation.Id, out var reason))
        {
            throw ReadOnly(reason);
        }
    }
}
