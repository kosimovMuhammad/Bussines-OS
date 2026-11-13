using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Notifications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class NotificationService(
    IAppDbContext db,
    IAuditLogService auditLog,
    IBackgroundTaskQueue backgroundQueue,
    ILogger<NotificationService> logger,
    IRealtimeNotifier? realtime = null,
    IFileStorageService? storage = null) : INotificationService
{
    private const string ConversationEntity = "conversation";
    private const string CallEntity = "call";

    public async Task<PagedResult<NotificationDto>> ListAsync(string userId, QueryNotificationsRequest query, CancellationToken cancellationToken = default)
    {
        var source = db.Notifications.Where(n => n.UserId == userId);

        if (query.IsRead is not null)
        {
            source = source.Where(n => n.IsRead == query.IsRead);
        }

        var total = await source.CountAsync(cancellationToken);
        var page = Math.Max(query.Page, 1);
        var limit = Math.Max(query.Limit, 1);

        var items = await source
            .OrderByDescending(n => n.UpdatedAt ?? n.CreatedAt)
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return new PagedResult<NotificationDto>(items.Select(ToDto).ToList(), page, limit, total);
    }

    public async Task<NotificationDto> GetAsync(string userId, string id, CancellationToken cancellationToken = default)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId, cancellationToken)
            ?? throw new NotFoundException("Notification not found");
        return ToDto(notification);
    }

    public async Task<NotificationDto> CreateAsync(string companyId, string actorUserId, CreateNotificationRequest request, CancellationToken cancellationToken = default)
    {
        var targetExists = await db.Users.AnyAsync(u => u.Id == request.TargetUserId && u.CompanyId == companyId, cancellationToken);
        if (!targetExists)
        {
            throw new NotFoundException("Target user not found in this company");
        }

        var notification = new Notification
        {
            CompanyId = companyId,
            UserId = request.TargetUserId,
            Type = request.Type,
            Title = request.Title,
            Body = request.Body,
            RelatedEntityType = request.RelatedEntityType,
            RelatedEntityId = request.RelatedEntityId,
        };

        db.Notifications.Add(notification);
        auditLog.Log(companyId, actorUserId, "notification.created", "Notification", notification.Id, new { targetUserId = request.TargetUserId, type = request.Type.ToString() });
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(companyId, [(notification, true)], cancellationToken);
        return ToDto(notification);
    }

    public async Task<int> GetUnreadCountAsync(string userId, CancellationToken cancellationToken = default) =>
        await db.Notifications.CountAsync(n => n.UserId == userId && !n.IsRead, cancellationToken);

    public async Task MarkReadAsync(string userId, string id, CancellationToken cancellationToken = default)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId, cancellationToken)
            ?? throw new NotFoundException("Notification not found");

        if (!notification.IsRead)
        {
            notification.IsRead = true;
            notification.ReadAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            await PublishAsync(notification.CompanyId, [(notification, false)], cancellationToken);
        }
    }

    public async Task MarkAllReadAsync(string userId, CancellationToken cancellationToken = default)
    {
        var unread = await db.Notifications.Where(n => n.UserId == userId && !n.IsRead).ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var notification in unread)
        {
            notification.IsRead = true;
            notification.ReadAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (unread.Count > 0)
        {
            // One event, not N: the count is 0 now and every row in the client's list is read.
            await PublishCountAsync(unread[0].CompanyId, userId, 0, cancellationToken);
        }
    }

    public async Task DeleteAsync(string userId, string id, CancellationToken cancellationToken = default)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId, cancellationToken)
            ?? throw new NotFoundException("Notification not found");

        db.Notifications.Remove(notification);
        auditLog.Log(notification.CompanyId, userId, "notification.deleted", "Notification", id, new { type = notification.Type.ToString() });
        await db.SaveChangesAsync(cancellationToken);
        if (!notification.IsRead)
        {
            await PublishCountAsync(notification.CompanyId, userId, await GetUnreadCountAsync(userId, cancellationToken), cancellationToken);
        }
    }

    public async Task NotifyAsync(string companyId, string userId, NotificationType type, string title, string body, string? relatedEntityType = null, string? relatedEntityId = null, CancellationToken cancellationToken = default)
    {
        var inAppEnabled = await IsChannelEnabledAsync(userId, type, NotificationChannel.InApp, cancellationToken);
        if (inAppEnabled)
        {
            var row = new Notification
            {
                CompanyId = companyId,
                UserId = userId,
                Type = type,
                Title = title,
                Body = body,
                RelatedEntityType = relatedEntityType,
                RelatedEntityId = relatedEntityId,
            };
            db.Notifications.Add(row);

            await db.SaveChangesAsync(cancellationToken);
            await PublishAsync(companyId, [(row, true)], cancellationToken);
        }

        var emailEnabled = await IsChannelEnabledAsync(userId, type, NotificationChannel.Email, cancellationToken);
        if (emailEnabled)
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (user is not null)
            {
                var recipientEmail = user.Email;
                var recipientName = user.Name;
                await backgroundQueue.QueueAsync(async (sp, ct) =>
                {
                    try
                    {
                        var mail = sp.GetRequiredService<IMailService>();
                        await mail.SendNotificationEmailAsync(recipientEmail, recipientName, title, body, ct);
                    }
                    catch (Exception ex)
                    {
                        var bgLogger = sp.GetRequiredService<ILogger<NotificationService>>();
                        bgLogger.LogError(ex, "Failed to send notification email to user {UserId}", userId);
                    }
                });
            }
        }

        var whatsAppEnabled = await IsChannelEnabledAsync(userId, type, NotificationChannel.WhatsApp, cancellationToken);
        if (whatsAppEnabled)
        {
            // TODO: no User.Phone field exists yet - once one is added, resolve the recipient's
            // phone number here and call IWhatsAppClient.SendPlatformTextMessageAsync, dispatched
            // via IBackgroundTaskQueue the same way the Email branch above does.
            logger.LogInformation("WhatsApp notification dispatch not yet implemented - no User.Phone source (userId={UserId}, type={Type})", userId, type);
        }
    }

    // ------------------------------------------------------------------ inbound chat messages (one row per user + conversation)

    public async Task NotifyInboundMessageAsync(Communication message, CancellationToken cancellationToken = default)
    {
        if (message.ConversationId is null || message.Direction != CommunicationDirection.Inbound)
        {
            return;
        }

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var changes = await BuildInboundChangesAsync(message, cancellationToken);
                if (changes.Count == 0)
                {
                    return;
                }

                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException) when (attempt == 1)
                {
                    // A concurrent inbound message created this user's unread row first (unique index): start over, now
                    // finding it and updating it instead.
                    DetachPendingNotifications();
                    continue;
                }

                await PublishAsync(message.CompanyId, changes, cancellationToken);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message itself is already committed; a failed bell must not fail the webhook (provider would retry it).
            DetachPendingNotifications();
            logger.LogWarning(ex, "Inbound-message notification failed for message {MessageId}", message.Id);
        }
    }

    private async Task<List<(Notification Notification, bool Created)>> BuildInboundChangesAsync(Communication message, CancellationToken cancellationToken)
    {
        var changes = new List<(Notification, bool)>();
        var companyId = message.CompanyId;
        var conversation = await db.Conversations.IgnoreQueryFilters().Include(c => c.Contact)
            .FirstOrDefaultAsync(c => c.Id == message.ConversationId && c.CompanyId == companyId, cancellationToken);
        if (conversation is null)
        {
            return changes;
        }

        var contact = conversation.Contact;

        // Same visibility as DataContext.ApplyConversationFilter: unlinked chat = Owner/Admin only; otherwise Owners,
        // plus everyone when the contact has no branch yet, plus the contact's own branch.
        var users = await db.Users.IgnoreQueryFilters()
            .Where(u => u.CompanyId == companyId && u.Status == UserStatus.Active)
            .Select(u => new { u.Id, u.Role, u.BranchId })
            .ToListAsync(cancellationToken);
        var recipients = users
            .Where(u => contact is null
                ? u.Role is Role.Owner or Role.Admin
                : u.Role == Role.Owner || contact.BranchId == null || contact.BranchId == u.BranchId)
            // Agents: only their own chats and the unassigned queue (RoleScopes).
            .Where(u => !u.Role.IsAgent() || conversation.AssignedUserId == null || conversation.AssignedUserId == u.Id)
            .Select(u => u.Id)
            .ToList();
        if (recipients.Count == 0)
        {
            return changes;
        }

        var overrides = await db.NotificationPreferences
            .Where(p => p.CompanyId == companyId && recipients.Contains(p.UserId) && p.Type == NotificationType.NewMessage && p.Channel == NotificationChannel.InApp)
            .ToDictionaryAsync(p => p.UserId, p => p.Enabled, cancellationToken);
        var defaultEnabled = DefaultNotificationPreferences.IsEnabledByDefault(NotificationType.NewMessage, NotificationChannel.InApp);
        var enabled = recipients.Where(id => overrides.TryGetValue(id, out var on) ? on : defaultEnabled).ToList();
        if (enabled.Count == 0)
        {
            return changes;
        }

        var unread = await db.Notifications
            .Where(n => n.CompanyId == companyId && n.RelatedEntityType == ConversationEntity && n.RelatedEntityId == conversation.Id && !n.IsRead && enabled.Contains(n.UserId))
            .ToDictionaryAsync(n => n.UserId, cancellationToken);

        var title = ConversationsService.DisplayName(conversation, contact);
        var body = message.Channel == CommunicationChannel.Email && !string.IsNullOrWhiteSpace(message.Subject)
            ? InboundMessagePreview.Truncate(message.Subject)
            : InboundMessagePreview.For(message);
        var now = DateTime.UtcNow;
        foreach (var userId in enabled)
        {
            if (unread.TryGetValue(userId, out var row))
            {
                row.UnreadCount++;
                changes.Add((row, false));
            }
            else
            {
                row = new Notification { CompanyId = companyId, UserId = userId, Type = NotificationType.NewMessage, RelatedEntityType = ConversationEntity, RelatedEntityId = conversation.Id, UnreadCount = 1, CreatedAt = now };
                db.Notifications.Add(row);
                changes.Add((row, true));
            }

            row.Channel = conversation.Channel;
            row.Title = title;
            row.Body = body;
            row.AvatarStorageKey = conversation.AvatarStorageKey;
            row.MessageId = message.Id;
            row.UpdatedAt = now;
        }

        return changes;
    }

    public async Task MarkConversationReadAsync(string companyId, string userId, string conversationId, CancellationToken cancellationToken = default)
    {
        var rows = await db.Notifications
            .Where(n => n.CompanyId == companyId && n.UserId == userId && n.RelatedEntityType == ConversationEntity && n.RelatedEntityId == conversationId && !n.IsRead)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            row.IsRead = true;
            row.ReadAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(companyId, rows.Select(r => (r, false)).ToList(), cancellationToken);
    }

    // ------------------------------------------------------------------ internal calls

    public async Task NotifyIncomingCallAsync(string companyId, string calleeUserId, string callId, string callerName, string? callerAvatarUrl, bool video, CancellationToken cancellationToken = default)
    {
        if (!await IsChannelEnabledAsync(calleeUserId, NotificationType.IncomingCall, NotificationChannel.InApp, cancellationToken))
        {
            return;
        }

        var row = new Notification
        {
            CompanyId = companyId, UserId = calleeUserId, Type = NotificationType.IncomingCall,
            Title = callerName, Body = video ? "Incoming video call" : "Incoming call",
            RelatedEntityType = CallEntity, RelatedEntityId = callId, AvatarStorageKey = callerAvatarUrl, UpdatedAt = DateTime.UtcNow,
        };
        db.Notifications.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(companyId, [(row, true)], cancellationToken);
    }

    // Answered / declined: the ringing notification has served its purpose.
    public async Task ResolveCallAsync(string companyId, string calleeUserId, string callId, CancellationToken cancellationToken = default)
    {
        var row = await db.Notifications.FirstOrDefaultAsync(
            n => n.CompanyId == companyId && n.UserId == calleeUserId && n.RelatedEntityType == CallEntity && n.RelatedEntityId == callId && !n.IsRead, cancellationToken);
        if (row is null)
        {
            return;
        }

        row.IsRead = true;
        row.ReadAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(companyId, [(row, false)], cancellationToken);
    }

    // Nobody answered: the ringing notification turns into "Missed call" (unread again, bumped to the top); calls that
    // never rang (callee offline / busy) have no row yet, so one is created.
    public async Task NotifyMissedCallAsync(string companyId, string calleeUserId, string callId, string callerName, string? callerAvatarUrl, bool video, CancellationToken cancellationToken = default)
    {
        var row = await db.Notifications.FirstOrDefaultAsync(
            n => n.CompanyId == companyId && n.UserId == calleeUserId && n.RelatedEntityType == CallEntity && n.RelatedEntityId == callId, cancellationToken);
        var wanted = await IsChannelEnabledAsync(calleeUserId, NotificationType.MissedCall, NotificationChannel.InApp, cancellationToken);
        if (!wanted)
        {
            if (row is { IsRead: false })
            {
                row.IsRead = true;
                row.ReadAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                await PublishAsync(companyId, [(row, false)], cancellationToken);
            }

            return;
        }

        var created = row is null;
        if (row is null)
        {
            row = new Notification { CompanyId = companyId, UserId = calleeUserId, RelatedEntityType = CallEntity, RelatedEntityId = callId };
            db.Notifications.Add(row);
        }

        row.Type = NotificationType.MissedCall;
        row.Title = callerName;
        row.Body = video ? "Missed video call" : "Missed call";
        row.AvatarStorageKey = callerAvatarUrl;
        row.IsRead = false;
        row.ReadAt = null;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(companyId, [(row, created)], cancellationToken);
    }

    // ------------------------------------------------------------------ real-time

    // NotificationCreated / NotificationUpdated (the full DTO) + UnreadNotificationCountChanged to each affected user's
    // own connections (all their tabs). Best effort: the rows are already saved.
    private async Task PublishAsync(string companyId, IReadOnlyList<(Notification Notification, bool Created)> changes, CancellationToken cancellationToken)
    {
        if (realtime is null || changes.Count == 0)
        {
            return;
        }

        try
        {
            var userIds = changes.Select(c => c.Notification.UserId).Distinct().ToList();
            var counts = await db.Notifications.Where(n => n.CompanyId == companyId && !n.IsRead && userIds.Contains(n.UserId))
                .GroupBy(n => n.UserId).Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);
            foreach (var (notification, created) in changes)
            {
                await realtime.PublishToUserAsync(companyId, notification.UserId, created ? "NotificationCreated" : "NotificationUpdated", ToDto(notification), cancellationToken);
            }

            foreach (var userId in userIds)
            {
                await realtime.PublishToUserAsync(companyId, userId, "UnreadNotificationCountChanged", new UnreadNotificationCountDto(counts.GetValueOrDefault(userId)), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing notification events failed");
        }
    }

    private async Task PublishCountAsync(string companyId, string userId, int count, CancellationToken cancellationToken)
    {
        if (realtime is null)
        {
            return;
        }

        try
        {
            await realtime.PublishToUserAsync(companyId, userId, "UnreadNotificationCountChanged", new UnreadNotificationCountDto(count), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing notification count failed");
        }
    }

    private void DetachPendingNotifications()
    {
        foreach (var entry in db.ChangeTracker.Entries<Notification>().Where(e => e.State is EntityState.Added or EntityState.Modified).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    public async Task<IReadOnlyList<NotificationPreferenceDto>> GetPreferencesAsync(string userId, CancellationToken cancellationToken = default)
    {
        var overrides = await db.NotificationPreferences
            .Where(p => p.UserId == userId)
            .ToDictionaryAsync(p => (p.Type, p.Channel), p => p.Enabled, cancellationToken);

        var result = new List<NotificationPreferenceDto>();
        foreach (var type in Enum.GetValues<NotificationType>())
        {
            foreach (var channel in Enum.GetValues<NotificationChannel>())
            {
                var enabled = overrides.TryGetValue((type, channel), out var overridden)
                    ? overridden
                    : DefaultNotificationPreferences.IsEnabledByDefault(type, channel);
                result.Add(new NotificationPreferenceDto(type.ToString(), channel.ToString(), enabled));
            }
        }

        return result;
    }

    public async Task UpdatePreferencesAsync(string companyId, string userId, UpdateNotificationPreferencesRequest request, CancellationToken cancellationToken = default)
    {
        foreach (var item in request.Preferences)
        {
            var existing = await db.NotificationPreferences
                .SingleOrDefaultAsync(p => p.UserId == userId && p.Type == item.Type && p.Channel == item.Channel, cancellationToken);

            var isDefault = item.Enabled == DefaultNotificationPreferences.IsEnabledByDefault(item.Type, item.Channel);

            if (isDefault)
            {
                // Matches the code default - no need to keep an override row (sparse storage).
                if (existing is not null)
                {
                    db.NotificationPreferences.Remove(existing);
                }

                continue;
            }

            if (existing is not null)
            {
                existing.Enabled = item.Enabled;
            }
            else
            {
                db.NotificationPreferences.Add(new NotificationPreference
                {
                    CompanyId = companyId,
                    UserId = userId,
                    Type = item.Type,
                    Channel = item.Channel,
                    Enabled = item.Enabled,
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> IsChannelEnabledAsync(string userId, NotificationType type, NotificationChannel channel, CancellationToken cancellationToken)
    {
        var overridden = await db.NotificationPreferences
            .Where(p => p.UserId == userId && p.Type == type && p.Channel == channel)
            .Select(p => (bool?)p.Enabled)
            .SingleOrDefaultAsync(cancellationToken);

        return overridden ?? DefaultNotificationPreferences.IsEnabledByDefault(type, channel);
    }

    private NotificationDto ToDto(Notification n) => new(
        n.Id, n.Type.ToString(), n.Title, n.Body, n.RelatedEntityType, n.RelatedEntityId, n.IsRead, n.CreatedAt, n.ReadAt,
        n.Channel?.ToString(), AvatarUrl(n.AvatarStorageKey), n.UpdatedAt ?? n.CreatedAt, n.UnreadCount, n.MessageId, DeepLink(n));

    // A storage key is presigned; a plain URL (a colleague's profile picture on call notifications) is passed through.
    private string? AvatarUrl(string? keyOrUrl)
    {
        if (string.IsNullOrEmpty(keyOrUrl))
        {
            return null;
        }

        return keyOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || keyOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? keyOrUrl
            : storage?.GetPresignedDownloadUrl(keyOrUrl);
    }

    // Frontend route to open when the notification is clicked. Chat: the conversation with the newest message focused.
    private static string? DeepLink(Notification n)
    {
        if (n.RelatedEntityId is null)
        {
            return null;
        }

        var id = Uri.EscapeDataString(n.RelatedEntityId);
        switch (n.RelatedEntityType)
        {
            case ConversationEntity:
                var channel = n.Channel is { } c ? $"channel={c.ToString().ToLowerInvariant()}&" : string.Empty;
                var message = n.MessageId is null ? string.Empty : $"&message={Uri.EscapeDataString(n.MessageId)}";
                return $"/communications?{channel}conversation={id}{message}";
            case CallEntity:
                return $"/calls?call={id}";
            default:
                return null;
        }
    }
}
