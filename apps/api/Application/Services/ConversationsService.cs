using System.Globalization;
using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Read side of the chat: the conversation list, one conversation, its message history, read state.
//
// Visibility: every conversation lookup goes through db.Conversations, whose global query filter already
// applies contact-branch scoping AND "unlinked chats are Owner/Admin only". A conversation the caller may
// not see is reported as 404 (not 403) so its existence does not leak. Every query also carries an explicit
// CompanyId predicate (defence in depth).
public class ConversationsService(
    IAppDbContext db,
    IFileStorageService storage,
    IUniqueViolationDetector uniqueViolations,
    IRealtimeNotifier? notifier = null,
    IChatEventPublisher? events = null,
    INotificationService? notifications = null,
    IAuditLogService? auditLog = null) : IConversationsService
{
    private const int DefaultLimit = 30;
    private const int MaxLimit = 100;
    private static readonly TimeSpan WhatsAppWindow = TimeSpan.FromHours(24);

    public async Task<ConversationPageDto> ListAsync(string companyId, string userId, QueryConversationsRequest q, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(q.Limit <= 0 ? DefaultLimit : q.Limit, 1, MaxLimit);

        // Instagram Primary / General / Requests: could not be verified in the provider docs (webhooks do not carry the folder,
        // the Page Conversations folder values are undocumented for Instagram Login), so it is refused instead of guessed.
        if (!string.IsNullOrWhiteSpace(q.Folder))
        {
            throw new ChannelFeatureNotSupportedException("Instagram", "conversation_folders");
        }

        var query = db.Conversations.Where(c => c.CompanyId == companyId && c.IsArchived == q.Archived);

        if (q.Channel is { } channel)
        {
            query = query.Where(c => c.Channel == channel);
        }

        if (!string.IsNullOrWhiteSpace(q.ContactId))
        {
            query = query.Where(c => c.ContactId == q.ContactId);
        }

        if (q.Linked is { } linked)
        {
            query = linked ? query.Where(c => c.ContactId != null) : query.Where(c => c.ContactId == null);
        }

        if (!string.IsNullOrWhiteSpace(q.AssignedTo))
        {
            if (q.AssignedTo == "none")
            {
                query = query.Where(c => c.AssignedUserId == null);
            }
            else
            {
                var assignee = q.AssignedTo == "me" ? userId : q.AssignedTo;
                query = query.Where(c => c.AssignedUserId == assignee);
            }
        }

        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim().ToLowerInvariant();
            query = query.Where(c =>
                (c.Contact != null && (c.Contact.FirstName.ToLower().Contains(term) || (c.Contact.LastName != null && c.Contact.LastName.ToLower().Contains(term))))
                || (c.ExternalDisplayName != null && c.ExternalDisplayName.ToLower().Contains(term))
                || (c.ExternalUsername != null && c.ExternalUsername.ToLower().Contains(term))
                || (c.LastMessagePreview != null && c.LastMessagePreview.ToLower().Contains(term)));
        }

        if (q.UnreadOnly)
        {
            var unread = UnreadMessages(companyId, userId);
            query = query.Where(c => unread.Any(m => m.ConversationId == c.Id));
        }

        if (TryDecodeCursor(q.Cursor, out var cursorAt, out var cursorId))
        {
            query = query.Where(c => (c.LastMessageAt ?? c.CreatedAt) < cursorAt
                || ((c.LastMessageAt ?? c.CreatedAt) == cursorAt && c.Id.CompareTo(cursorId) < 0));
        }

        var rows = await query
            .Include(c => c.Contact)
            .Include(c => c.AssignedUser)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > limit;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var items = await BuildDtosAsync(companyId, userId, rows, cancellationToken);
        var next = hasMore && rows.Count > 0 ? EncodeCursor(rows[^1]) : null;
        return new ConversationPageDto(items, next, hasMore);
    }

    public async Task<ConversationDto> GetAsync(string companyId, string userId, string conversationId, CancellationToken cancellationToken = default)
    {
        var conversation = await db.Conversations
            .Include(c => c.Contact).Include(c => c.AssignedUser)
            .SingleOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Conversation not found");

        return (await BuildDtosAsync(companyId, userId, [conversation], cancellationToken))[0];
    }

    public async Task<MessagePageDto> ListMessagesAsync(string companyId, string userId, string conversationId, string? before, int limit, string? around = null, string? after = null, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit <= 0 ? 50 : limit, 1, MaxLimit);
        if (new[] { before, around, after }.Count(s => !string.IsNullOrWhiteSpace(s)) > 1)
        {
            throw new BadRequestException("Use only one of 'before', 'after' and 'around'");
        }

        var conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);
        var visible = VisibleMessages(companyId, userId).Where(m => m.ConversationId == conversation.Id);

        // Newest-first slice strictly older than the anchor (limit + 1 rows so "has more" is known without a count).
        async Task<List<Communication>> OlderThanAsync(Anchor a, int take) => await WithDetails(visible
                .Where(m => m.Timestamp < a.Timestamp || (m.Timestamp == a.Timestamp && m.Id.CompareTo(a.Id) < 0)))
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).Take(take + 1).ToListAsync(cancellationToken);

        // Oldest-first slice strictly newer than the anchor.
        async Task<List<Communication>> NewerThanAsync(Anchor a, int take) => await WithDetails(visible
                .Where(m => m.Timestamp > a.Timestamp || (m.Timestamp == a.Timestamp && m.Id.CompareTo(a.Id) > 0)))
            .OrderBy(m => m.Timestamp).ThenBy(m => m.Id).Take(take + 1).ToListAsync(cancellationToken);

        List<Communication> rows;
        bool hasOlder = false, hasNewer = false;
        if (!string.IsNullOrWhiteSpace(around))
        {
            // A window centred on the message (jump to a pinned / replied / searched message that is not loaded yet).
            var target = await WithDetails(visible.Where(m => m.Id == around)).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException("Message not found");
            var anchor = new Anchor(target.Timestamp, target.Id);
            var olderCount = limit / 2;
            var newerCount = Math.Max(limit - olderCount - 1, 0);
            var older = await OlderThanAsync(anchor, olderCount);
            var newer = await NewerThanAsync(anchor, newerCount);
            hasOlder = older.Count > olderCount;
            hasNewer = newer.Count > newerCount;
            older = older.Take(olderCount).ToList();
            newer = newer.Take(newerCount).ToList();
            older.Reverse();
            rows = [.. older, target, .. newer];
        }
        else if (!string.IsNullOrWhiteSpace(after))
        {
            var anchor = await AnchorAsync(companyId, conversation.Id, after, "after", cancellationToken);
            rows = await NewerThanAsync(anchor, limit);
            hasNewer = rows.Count > limit;
            rows = rows.Take(limit).ToList();
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(before))
            {
                var anchor = await AnchorAsync(companyId, conversation.Id, before, "before", cancellationToken);
                rows = await OlderThanAsync(anchor, limit);
            }
            else
            {
                rows = await WithDetails(visible).OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).Take(limit + 1).ToListAsync(cancellationToken);
            }

            hasOlder = rows.Count > limit;
            rows = rows.Take(limit).ToList();
            rows.Reverse();
        }

        var contact = conversation.ContactId is null ? null : await db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
        var customerName = DisplayName(conversation, contact);
        var dtos = await MapMessagesAsync(companyId, userId, rows, customerName, cancellationToken);
        return new MessagePageDto(dtos, hasOlder && rows.Count > 0 ? rows[0].Id : null, hasOlder, hasNewer && rows.Count > 0 ? rows[^1].Id : null, hasNewer);
    }

    public async Task<MessageSearchPageDto> SearchMessagesAsync(string companyId, string userId, string conversationId, string query, string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        var term = query?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(term))
        {
            throw new BadRequestException("Query parameter 'q' is required");
        }

        limit = Math.Clamp(limit <= 0 ? 20 : limit, 1, MaxLimit);
        var conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);

        // Deleted-for-everyone messages keep an empty placeholder, so they never match; "deleted for me" ones are hidden.
        var matches = VisibleMessages(companyId, userId).Where(m => m.ConversationId == conversation.Id && m.DeletedAt == null
            && (m.Content.ToLower().Contains(term) || (m.Subject != null && m.Subject.ToLower().Contains(term))));

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var anchor = await AnchorAsync(companyId, conversation.Id, cursor, "cursor", cancellationToken);
            matches = matches.Where(m => m.Timestamp < anchor.Timestamp || (m.Timestamp == anchor.Timestamp && m.Id.CompareTo(anchor.Id) < 0));
        }

        var rows = await matches.Include(m => m.SenderUser).Include(m => m.Attachments)
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
            .Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        rows = rows.Take(limit).ToList();

        var contact = conversation.ContactId is null ? null : await db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
        var customerName = DisplayName(conversation, contact);
        var items = rows.Select(m => new MessageSearchHitDto(
            m.Id, conversation.Id, m.Timestamp, m.Content, m.Direction.ToString(),
            m.Direction == CommunicationDirection.Outbound ? m.SenderUser?.Name : customerName,
            m.Attachments.Count > 0, m.Id)).ToList();
        return new MessageSearchPageDto(items, hasMore && rows.Count > 0 ? rows[^1].Id : null, hasMore);
    }

    private sealed record Anchor(DateTime Timestamp, string Id);

    private static IQueryable<Communication> WithDetails(IQueryable<Communication> q) =>
        q.Include(m => m.Attachments).Include(m => m.Reactions).Include(m => m.SenderUser).AsSplitQuery();

    private async Task<Anchor> AnchorAsync(string companyId, string conversationId, string messageId, string parameter, CancellationToken cancellationToken) =>
        await db.Communications
            .Where(m => m.Id == messageId && m.ConversationId == conversationId && m.CompanyId == companyId)
            .Select(m => new Anchor(m.Timestamp, m.Id))
            .FirstOrDefaultAsync(cancellationToken)
        ?? throw new BadRequestException($"Unknown '{parameter}' message");

    public async Task<ConversationReadResultDto> MarkReadAsync(string companyId, string userId, string conversationId, MarkConversationReadRequest request, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);

        Communication? target;
        if (!string.IsNullOrWhiteSpace(request.MessageId))
        {
            target = await VisibleMessages(companyId, userId).FirstOrDefaultAsync(m => m.Id == request.MessageId && m.ConversationId == conversation.Id, cancellationToken)
                ?? throw new NotFoundException("Message not found");
        }
        else
        {
            target = await VisibleMessages(companyId, userId).Where(m => m.ConversationId == conversation.Id)
                .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).FirstOrDefaultAsync(cancellationToken);
        }

        if (target is not null)
        {
            for (var attempt = 1; ; attempt++)
            {
                var state = await db.ConversationReadStates.FirstOrDefaultAsync(
                    r => r.ConversationId == conversation.Id && r.UserId == userId && r.CompanyId == companyId, cancellationToken);
                if (state is null)
                {
                    state = new ConversationReadState { ConversationId = conversation.Id, UserId = userId, CompanyId = companyId };
                    db.ConversationReadStates.Add(state);
                }

                // The marker only moves forward: marking an older message never re-opens newer ones as unread.
                var current = state.LastReadMessageId is null
                    ? null
                    : await db.Communications.Where(m => m.Id == state.LastReadMessageId).Select(m => new { m.Timestamp, m.Id }).FirstOrDefaultAsync(cancellationToken);
                if (current is null || target.Timestamp > current.Timestamp || (target.Timestamp == current.Timestamp && string.CompareOrdinal(target.Id, current.Id) > 0))
                {
                    state.LastReadMessageId = target.Id;
                }

                state.LastReadAt = DateTime.UtcNow;

                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (DbUpdateException ex) when (attempt == 1 && uniqueViolations.IsUniqueViolation(ex))
                {
                    // Another request created this user's read state first - redo against fresh state.
                    db.ChangeTracker.Clear();
                    conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);
                }
            }
        }

        var unread = await UnreadMessages(companyId, userId).CountAsync(m => m.ConversationId == conversation.Id, cancellationToken);
        var marker = await db.ConversationReadStates.Where(r => r.ConversationId == conversation.Id && r.UserId == userId).Select(r => r.LastReadMessageId).FirstOrDefaultAsync(cancellationToken);

        // The bell entry for this chat is read too - unless the caller only marked an OLDER message and newer ones are still unread.
        if (notifications is not null && (string.IsNullOrWhiteSpace(request.MessageId) || unread == 0))
        {
            try
            {
                await notifications.MarkConversationReadAsync(companyId, userId, conversation.Id, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the read state is already saved; the bell can be cleared from the notifications list
            }
        }

        if (notifier is not null)
        {
            try
            {
                // Who has read up to where (for "seen" ticks) goes to the people who have this chat open; the reader's other
                // tabs/devices get their new unread counter.
                await notifier.PublishToConversationAsync(companyId, conversation.Id, "ReadReceipt",
                    new { conversationId = conversation.Id, userId, lastReadMessageId = marker, readAt = DateTime.UtcNow }, null, cancellationToken);
                await notifier.PublishToUserAsync(companyId, userId, "UnreadCountsChanged",
                    new { conversationId = conversation.Id, channel = conversation.Channel.ToString(), unreadCount = unread }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // realtime is best effort: the read state is already saved
            }
        }

        return new ConversationReadResultDto(conversation.Id, marker, unread);
    }

    public async Task<ConversationDto> UpdateAsync(string companyId, string userId, string conversationId, UpdateConversationRequest request, Role role = Role.ReadOnly, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);
        var previousAssignee = conversation.AssignedUserId;

        if (request.IsBlocked is { } blocked)
        {
            // Blocking can happen when reporting a message; lifting a block is a supervisor decision.
            if (!blocked && role is not (Role.Owner or Role.Admin))
            {
                throw new ForbiddenException("Only an Owner or Admin can unblock a conversation");
            }

            conversation.IsBlocked = blocked;
            conversation.BlockedAt = blocked ? DateTime.UtcNow : null;
            conversation.BlockedByUserId = blocked ? userId : null;
        }

        if (request.IsArchived is { } archived)
        {
            conversation.IsArchived = archived;
        }

        if (request.ClearAssignee)
        {
            conversation.AssignedUserId = null;
        }
        else if (request.AssignedUserId is not null)
        {
            var exists = await db.Users.AnyAsync(u => u.Id == request.AssignedUserId && u.CompanyId == companyId, cancellationToken);
            if (!exists)
            {
                throw new NotFoundException("User not found");
            }

            conversation.AssignedUserId = request.AssignedUserId;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (events is not null)
        {
            var contact = conversation.ContactId is null ? null : await db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
            var last = conversation.LastMessageId is null ? null : await db.Communications.FirstOrDefaultAsync(m => m.Id == conversation.LastMessageId && m.CompanyId == companyId, cancellationToken);
            await events.ConversationAsync("ConversationUpdated", companyId, conversation.Id, ToUpdateDto(conversation, contact, last, storage), cancellationToken,
                previousAssigneeId: previousAssignee != conversation.AssignedUserId ? previousAssignee : null);
        }

        // An agent who just handed the chat to a colleague can no longer see it (RoleScopes); answer with the
        // final state once instead of a confusing 404 for an update that succeeded.
        if (role.IsAgent() && conversation.AssignedUserId is not null && conversation.AssignedUserId != userId)
        {
            var handedOver = await db.Conversations.IgnoreQueryFilters()
                .Include(c => c.Contact).Include(c => c.AssignedUser)
                .SingleAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken);
            return (await BuildDtosAsync(companyId, userId, [handedOver], cancellationToken))[0];
        }

        return await GetAsync(companyId, userId, conversationId, cancellationToken);
    }

    public async Task<ConversationDto> OpenAsync(string companyId, string userId, OpenConversationRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        for (var attempt = 1; ; attempt++)
        {
            string account;
            string thread;
            switch (request.Channel)
            {
                case CommunicationChannel.Sms:
                    account = await db.SmsAccounts.Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt).Select(a => a.Id).FirstOrDefaultAsync(cancellationToken)
                        ?? throw new CodedAppException("no_sms_account", "No SMS gateway is connected.", 422);
                    thread = SmsPhone.Normalize(contact.Phone);
                    break;
                case CommunicationChannel.Whatsapp:
                    account = await db.WhatsAppAccounts.Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt).Select(a => a.Id).FirstOrDefaultAsync(cancellationToken)
                        ?? throw new CodedAppException("no_whatsapp_account", "No WhatsApp account is connected.", 422);
                    thread = string.IsNullOrWhiteSpace(contact.Phone) ? throw new BadRequestException("Contact has no phone number") : WhatsAppPhoneNumberNormalizer.NormalizeForMatching(contact.Phone);
                    break;
                case CommunicationChannel.Email:
                    account = await db.OAuthConnections.Where(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft))
                            .OrderByDescending(c => c.UpdatedAt).Select(c => c.Id).FirstOrDefaultAsync(cancellationToken)
                        ?? throw new CodedAppException("no_email_account", "No email account is connected.", 422);
                    thread = string.IsNullOrWhiteSpace(contact.Email) ? throw new BadRequestException("Contact has no email address") : contact.Email.Trim().ToLowerInvariant();
                    break;
                case CommunicationChannel.ManualNote:
                    account = ConversationWriter.ManualAccount;
                    thread = contact.Id;
                    break;
                default:
                    // Telegram / Instagram: a thread exists only after the customer wrote to the connected account.
                    var existing = await db.Conversations.Where(c => c.CompanyId == companyId && c.ContactId == contact.Id && c.Channel == request.Channel)
                        .OrderByDescending(c => c.LastMessageAt).Select(c => c.Id).FirstOrDefaultAsync(cancellationToken);
                    if (existing is not null)
                    {
                        return await GetAsync(companyId, userId, existing, cancellationToken);
                    }

                    // The chat was deleted in the CRM, but the customer did write to us once: the chat link
                    // (kept on delete) still knows the thread, so the chat is simply opened again, empty.
                    var reopened = await ReopenFromChatLinkAsync(companyId, contact.Id, request.Channel, cancellationToken)
                        ?? throw new CodedAppException("customer_must_message_first", $"{request.Channel} chats start when the customer writes first.", 422);
                    (account, thread) = reopened;
                    break;
            }

            var conversation = await ConversationWriter.FindOrAddAsync(db, companyId, request.Channel, account, thread, contact.Id, adoptLegacy: request.Channel is CommunicationChannel.Whatsapp or CommunicationChannel.Email, cancellationToken);
            await AttachChatLinkAsync(companyId, contact.Id, request.Channel, conversation, cancellationToken);
            if (await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
            {
                return await GetAsync(companyId, userId, conversation.Id, cancellationToken);
            }

            if (attempt >= 2)
            {
                throw new ConflictException("Could not open the conversation because of a concurrent update. Please try again.");
            }
        }
    }

    // Account + thread of the contact's Telegram / Instagram chat link, or null when the customer never wrote.
    private async Task<(string Account, string Thread)?> ReopenFromChatLinkAsync(string companyId, string contactId, CommunicationChannel channel, CancellationToken cancellationToken)
    {
        switch (channel)
        {
            case CommunicationChannel.Telegram:
            {
                var link = await db.TelegramChatLinks.IgnoreQueryFilters()
                    .Where(l => l.CompanyId == companyId && l.ContactId == contactId)
                    .OrderByDescending(l => l.LinkedAt ?? l.CreatedAt).FirstOrDefaultAsync(cancellationToken);
                if (link is null)
                {
                    return null;
                }

                // A link from before per-bot links (empty / "legacy" account) or of a bot that was removed:
                // the chat goes on through the bot that is connected now, the one the reply will arrive on.
                var linkBotActive = !string.IsNullOrEmpty(link.TelegramAccountId) && await db.TelegramAccounts.IgnoreQueryFilters()
                    .AnyAsync(a => a.Id == link.TelegramAccountId && a.CompanyId == companyId && a.IsActive, cancellationToken);
                if (!linkBotActive)
                {
                    var bot = await db.TelegramAccounts.IgnoreQueryFilters()
                        .Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt)
                        .Select(a => a.Id).FirstOrDefaultAsync(cancellationToken);
                    if (bot is not null)
                    {
                        link.TelegramAccountId = bot;
                    }
                }

                return (link.TelegramAccountId, link.ChatId.ToString());
            }
            case CommunicationChannel.Instagram:
            {
                var link = await db.InstagramConversationLinks.IgnoreQueryFilters()
                    .Where(l => l.CompanyId == companyId && l.ContactId == contactId)
                    .OrderByDescending(l => l.LinkedAt ?? l.CreatedAt).FirstOrDefaultAsync(cancellationToken);
                if (link is null)
                {
                    return null;
                }

                var account = await ConversationWriter.OldestActiveInstagramAccountIdAsync(db, companyId, cancellationToken);
                return (account, link.InstagramScopedId);
            }
            default:
                return null;
        }
    }

    // A reopened Telegram / Instagram chat: point its link at the conversation again and restore the
    // customer's handle, so replies and the next inbound message land in this same chat.
    private async Task AttachChatLinkAsync(string companyId, string contactId, CommunicationChannel channel, Conversation conversation, CancellationToken cancellationToken)
    {
        if (channel == CommunicationChannel.Telegram)
        {
            if (!long.TryParse(conversation.ExternalThreadId, out var chatId))
            {
                return;
            }

            var link = await db.TelegramChatLinks.IgnoreQueryFilters().FirstOrDefaultAsync(
                l => l.CompanyId == companyId && l.ContactId == contactId && l.ChatId == chatId, cancellationToken);
            if (link is null)
            {
                return;
            }

            link.ConversationId = conversation.Id;
            conversation.ExternalUsername ??= link.TelegramUsername;
            var fullName = string.Join(' ', new[] { link.TelegramFirstName, link.TelegramLastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (fullName.Length > 0)
            {
                conversation.ExternalDisplayName ??= fullName;
            }
        }
        else if (channel == CommunicationChannel.Instagram)
        {
            var link = await db.InstagramConversationLinks.IgnoreQueryFilters().FirstOrDefaultAsync(
                l => l.CompanyId == companyId && l.ContactId == contactId && l.InstagramScopedId == conversation.ExternalThreadId, cancellationToken);
            if (link is null)
            {
                return;
            }

            link.ConversationId = conversation.Id;
            conversation.ExternalUsername ??= link.InstagramUsername;
        }
    }

    public async Task<UnreadCountsDto> GetUnreadCountsAsync(string companyId, string userId, CancellationToken cancellationToken = default)
    {
        // Archived conversations don't count towards the tab badges.
        var perConversation = await UnreadMessages(companyId, userId)
            .Where(m => db.Conversations.Any(c => c.Id == m.ConversationId && !c.IsArchived))
            .GroupBy(m => new { m.Channel, m.ConversationId })
            .Select(g => new { g.Key.Channel, g.Key.ConversationId, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var channels = perConversation
            .GroupBy(x => x.Channel)
            .OrderBy(g => (int)g.Key)
            .Select(g => new ChannelUnreadDto(g.Key.ToString(), g.Sum(x => x.Count), g.Count()))
            .ToList();
        return new UnreadCountsDto(channels.Sum(c => c.UnreadCount), channels.Sum(c => c.UnreadConversations), channels);
    }

    // ------------------------------------------------------------------ queries

    // Deletes a chat and its whole message history from the CRM, for every user (the customer's own app
    // keeps its copy - nothing is sent to the provider). Deliberate and explicit: the database refuses to
    // drop messages as a side effect (conversation -> communications FK is Restrict), so the messages are
    // removed first, on purpose. Attachments, reactions, edits and reports go with their messages (cascade);
    // the Telegram/Instagram chat link is kept (its conversation id is cleared), so the customer's next
    // message simply opens a fresh chat. Only visible chats can be deleted (same rules as reading them).
    public async Task DeleteAsync(string companyId, string userId, string conversationId, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireVisibleAsync(companyId, conversationId, cancellationToken);
        var contact = conversation.ContactId is null
            ? null
            : await db.Contacts.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);

        // Files live in our storage; collect their keys before the rows are gone.
        var fileKeys = await db.MessageAttachments.IgnoreQueryFilters()
            .Where(a => a.Communication.ConversationId == conversation.Id && a.Communication.CompanyId == companyId)
            .Select(a => a.StorageKey)
            .Where(k => k != "")
            .ToListAsync(cancellationToken);
        if (!string.IsNullOrEmpty(conversation.AvatarStorageKey))
        {
            fileKeys.Add(conversation.AvatarStorageKey);
        }

        int messageCount;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            messageCount = await db.Communications.IgnoreQueryFilters()
                .Where(m => m.ConversationId == conversation.Id && m.CompanyId == companyId)
                .ExecuteDeleteAsync(cancellationToken);

            // The bell's "new message in <chat>" entries would otherwise open a chat that no longer exists.
            await db.Notifications.IgnoreQueryFilters()
                .Where(n => n.CompanyId == companyId && n.RelatedEntityType == "conversation" && n.RelatedEntityId == conversation.Id)
                .ExecuteDeleteAsync(cancellationToken);

            await db.Conversations.IgnoreQueryFilters()
                .Where(c => c.Id == conversation.Id && c.CompanyId == companyId)
                .ExecuteDeleteAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }

        db.ChangeTracker.Clear();
        if (auditLog is not null)
        {
            auditLog.Log(companyId, userId, "conversation.deleted", "Conversation", conversation.Id,
                new { channel = conversation.Channel.ToString(), contactId = conversation.ContactId, messages = messageCount });
            await db.SaveChangesAsync(cancellationToken);
        }

        if (events is not null)
        {
            await events.ConversationDeletedAsync(conversation, contact, cancellationToken);
        }

        foreach (var key in fileKeys.Distinct())
        {
            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An orphaned file is harmless; the chat is already gone.
            }
        }
    }

    public async Task<BulkDeleteConversationsResult> BulkDeleteAsync(string companyId, string userId, IReadOnlyList<string> conversationIds, CancellationToken cancellationToken = default)
    {
        var deleted = 0;
        var failed = new List<string>();
        foreach (var id in conversationIds.Distinct())
        {
            try
            {
                await DeleteAsync(companyId, userId, id, cancellationToken);
                deleted++;
            }
            catch (NotFoundException)
            {
                failed.Add(id); // not there, or not visible to this user
            }
        }

        return new BulkDeleteConversationsResult(deleted, failed);
    }

    private async Task<Conversation> RequireVisibleAsync(string companyId, string conversationId, CancellationToken cancellationToken) =>
        await db.Conversations.SingleOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken)
        ?? throw new NotFoundException("Conversation not found");

    // Messages this user may see: not "deleted for me", and the conversation itself is visible to them.
    // (Messages deleted for EVERYONE stay in the result as placeholders.)
    private IQueryable<Communication> VisibleMessages(string companyId, string userId) =>
        db.Communications.Where(m => m.CompanyId == companyId
            && !db.MessageHiddenForUsers.Any(h => h.CommunicationId == m.Id && h.UserId == userId)
            && db.Conversations.Any(c => c.Id == m.ConversationId));

    // Unread = inbound, not deleted, not hidden, in a conversation the user can see, that sorts after the
    // user's LastReadMessageId by (Timestamp, Id). No read state (or no marker) = everything is unread.
    private IQueryable<Communication> UnreadMessages(string companyId, string userId) =>
        VisibleMessages(companyId, userId).Where(m => m.Direction == CommunicationDirection.Inbound && m.DeletedAt == null
            && (!db.ConversationReadStates.Any(r => r.ConversationId == m.ConversationId && r.UserId == userId && r.LastReadMessageId != null)
                || db.ConversationReadStates.Any(r => r.ConversationId == m.ConversationId && r.UserId == userId && r.LastReadMessageId != null
                    && db.Communications.Any(lm => lm.Id == r.LastReadMessageId
                        && (m.Timestamp > lm.Timestamp || (m.Timestamp == lm.Timestamp && m.Id.CompareTo(lm.Id) > 0))))));

    // ------------------------------------------------------------------ mapping

    private async Task<List<ConversationDto>> BuildDtosAsync(string companyId, string userId, List<Conversation> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(c => c.Id).ToList();
        var lastIds = rows.Where(c => c.LastMessageId != null).Select(c => c.LastMessageId!).ToList();

        var unread = (await UnreadMessages(companyId, userId).Where(m => ids.Contains(m.ConversationId!))
                .GroupBy(m => m.ConversationId).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(cancellationToken))
            .ToDictionary(x => x.Id!, x => x.Count);

        var lastInbound = (await db.Communications
                .Where(m => m.CompanyId == companyId && ids.Contains(m.ConversationId!) && m.Direction == CommunicationDirection.Inbound && m.DeletedAt == null)
                .GroupBy(m => m.ConversationId).Select(g => new { Id = g.Key, At = g.Max(m => m.Timestamp) }).ToListAsync(cancellationToken))
            .ToDictionary(x => x.Id!, x => x.At);

        var lastMessages = (await db.Communications.Where(m => m.CompanyId == companyId && lastIds.Contains(m.Id))
                .Select(m => new { m.Id, m.Direction, m.Status, m.DeletedAt }).ToListAsync(cancellationToken))
            .ToDictionary(x => x.Id);

        var readOnly = await ConversationSendability.ReadOnlyReasonsAsync(db, companyId, rows, cancellationToken);
        return rows.Select(c =>
        {
            lastMessages.TryGetValue(c.LastMessageId ?? string.Empty, out var last);
            var hasInbound = lastInbound.TryGetValue(c.Id, out var inboundAt);
            DateTime? windowExpires = c.Channel == CommunicationChannel.Whatsapp && hasInbound ? inboundAt + WhatsAppWindow : null;
            return new ConversationDto(
                c.Id, c.Channel.ToString(), c.ChannelAccountId, c.ContactId, c.ContactId is not null,
                DisplayName(c, c.Contact), c.ExternalUsername, AvatarUrl(c), c.IsVerified,
                last?.DeletedAt is not null ? null : c.LastMessagePreview, c.LastMessageAt,
                last?.Direction.ToString(), last?.Status.ToString(),
                hasInbound ? inboundAt : null,
                unread.GetValueOrDefault(c.Id), c.IsArchived, c.IsBlocked, c.AssignedUserId, c.AssignedUser?.Name,
                windowExpires, c.CreatedAt, null, !readOnly.ContainsKey(c.Id), readOnly.GetValueOrDefault(c.Id));
        }).ToList();
    }

    public static ConversationUpdateDto ToUpdateDto(Conversation c, Contact? contact, Communication? last, IFileStorageService storage) => new(
        c.Id, c.Channel.ToString(), c.ContactId, DisplayName(c, contact), c.ExternalUsername,
        string.IsNullOrEmpty(c.AvatarStorageKey) ? null : storage.GetPresignedDownloadUrl(c.AvatarStorageKey), c.IsVerified,
        c.LastMessageId, last?.DeletedAt is not null ? null : c.LastMessagePreview, c.LastMessageAt,
        last?.Direction.ToString(), last?.Status.ToString(), c.IsArchived, c.IsBlocked, c.AssignedUserId);

    public static string DisplayName(Conversation c, Contact? contact)
    {
        if (contact is not null)
        {
            var name = $"{contact.FirstName} {contact.LastName}".Trim();
            if (name.Length > 0)
            {
                return name;
            }
        }

        if (!string.IsNullOrWhiteSpace(c.ExternalDisplayName))
        {
            return c.ExternalDisplayName;
        }

        if (!string.IsNullOrWhiteSpace(c.ExternalUsername))
        {
            return "@" + c.ExternalUsername;
        }

        return c.ExternalThreadId;
    }

    private string? AvatarUrl(Conversation c) => string.IsNullOrEmpty(c.AvatarStorageKey) ? null : storage.GetPresignedDownloadUrl(c.AvatarStorageKey);

    private async Task<List<MessageDto>> MapMessagesAsync(string companyId, string userId, List<Communication> rows, string customerName, CancellationToken cancellationToken)
    {
        var replyIds = rows.Where(m => m.ReplyToCommunicationId != null).Select(m => m.ReplyToCommunicationId!).Distinct().ToList();
        var replies = replyIds.Count == 0
            ? new Dictionary<string, Communication>()
            : (await db.Communications.Include(m => m.Attachments).Include(m => m.SenderUser)
                .Where(m => m.CompanyId == companyId && replyIds.Contains(m.Id)).ToListAsync(cancellationToken)).ToDictionary(m => m.Id);

        return rows.Select(m => MapMessage(m, userId, customerName, replies, storage)).ToList();
    }

    public static MessageDto MapMessage(Communication m, string userId, string customerName, IReadOnlyDictionary<string, Communication> replies, IFileStorageService storage)
    {
        var deleted = m.DeletedAt is not null;
        string? SenderOf(Communication x) => x.Direction == CommunicationDirection.Outbound ? x.SenderUser?.Name : customerName;

        ReplyPreviewDto? reply = null;
        if (m.ReplyToCommunicationId is not null && replies.TryGetValue(m.ReplyToCommunicationId, out var original))
        {
            var originalDeleted = original.DeletedAt is not null;
            reply = new ReplyPreviewDto(
                original.Id, SenderOf(original), original.Direction.ToString(),
                originalDeleted ? string.Empty : InboundMessagePreview.Truncate(original.Content),
                originalDeleted, !originalDeleted && original.Attachments.Count > 0);
        }

        var reactions = deleted
            ? new List<MessageReactionDto>()
            : m.Reactions.GroupBy(r => r.Emoji).OrderBy(g => g.Min(r => r.CreatedAt)).Select(g => new MessageReactionDto(
                g.Key, g.Count(), g.Any(r => r.UserId == userId), g.Where(r => r.UserId != null).Select(r => r.UserId!).ToList())).ToList();

        var attachments = deleted
            ? new List<MessageAttachmentDto>()
            : m.Attachments.OrderBy(a => a.CreatedAt).Select(a => new MessageAttachmentDto(
                a.Id, a.Type.ToString(), a.MimeType, a.SizeBytes, a.Type == MessageAttachmentType.Link ? a.LinkTitle ?? a.FileName : a.FileName, a.DurationSec, a.Waveform, a.Width, a.Height,
                a.Type == MessageAttachmentType.Link ? a.LinkUrl : string.IsNullOrEmpty(a.StorageKey) ? null : storage.GetPresignedDownloadUrl(a.StorageKey))).ToList();

        return new MessageDto(
            m.Id, m.ConversationId ?? string.Empty, m.ContactId, m.Channel.ToString(), m.Direction.ToString(),
            deleted ? string.Empty : m.Content, m.Status.ToString(), m.ErrorCode, m.Timestamp,
            m.SenderUserId, SenderOf(m), m.SenderExternalId, reply, m.ForwardedFromCommunicationId,
            reactions, attachments, m.EditedAt is not null && !deleted, m.EditedAt, deleted, m.DeletedAt,
            m.IsPinned && !deleted, m.PinnedAt, m.DeliveredAt, m.ReadAt,
            deleted ? null : ParseButtons(m.ButtonsJson),
            deleted ? null : m.Subject, deleted ? null : m.HtmlBody);
    }

    private static IReadOnlyList<IReadOnlyList<MessageButtonDto>>? ParseButtons(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<List<MessageButtonDto>>>(json, ButtonJson)
                ?.Select(row => (IReadOnlyList<MessageButtonDto>)row).ToList();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static readonly System.Text.Json.JsonSerializerOptions ButtonJson = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    // ------------------------------------------------------------------ cursor

    // Opaque cursor = (sort key ticks, id) of the last conversation on the page.
    private static string EncodeCursor(Conversation c)
    {
        var key = c.LastMessageAt ?? c.CreatedAt;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{key.Ticks.ToString(CultureInfo.InvariantCulture)}|{c.Id}"))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static bool TryDecodeCursor(string? cursor, out DateTime at, out string id)
    {
        at = default;
        id = string.Empty;
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|', 2);
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            {
                throw new BadRequestException("Invalid cursor");
            }

            at = new DateTime(ticks, DateTimeKind.Utc);
            id = parts[1];
            return true;
        }
        catch (FormatException)
        {
            throw new BadRequestException("Invalid cursor");
        }
    }
}
