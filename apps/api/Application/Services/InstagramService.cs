using System.Data.Common;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class InstagramService(
    IAppDbContext db,
    IInstagramApiClient client,
    ITokenCipher tokenCipher,
    IOAuthStateService oauthState,
    IRealtimeNotifier notifier,
    INotificationService notifications,
    ILogger<InstagramService> logger,
    IAuditLogService auditLog,
    IUniqueViolationDetector uniqueViolations,
    IChatEventPublisher? events = null,
    IInboundMediaStore? media = null,
    IRemoteImageDownloader? downloader = null,
    IBackgroundTaskQueue? backgroundQueue = null) : IInstagramService
{
    public async Task<IReadOnlyList<InstagramAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var accounts = await db.InstagramAccounts.Where(a => a.CompanyId == companyId).ToListAsync(cancellationToken);
        return accounts.Select(ToDto).ToList();
    }

    // Legacy manual-paste path - kept as a fallback (e.g. for a token obtained outside the
    // app's own OAuth flow), but GetAuthUrl/HandleOAuthCallbackAsync below is the flow the
    // frontend should actually drive: it never exposes a raw token to the user's clipboard.
    public async Task<InstagramAccountDto> ConnectAccountAsync(string companyId, ConnectInstagramAccountRequest request, CancellationToken cancellationToken = default)
    {
        var accountInfo = await client.GetAccountInfoAsync(request.AccessToken, cancellationToken);
        var account = await UpsertAccountAsync(companyId, accountInfo, request.AccessToken, null, cancellationToken);
        return ToDto(account);
    }

    public string GetAuthUrl(string userId, string companyId, string? locale = null) =>
        client.GetAuthUrl(oauthState.Create(userId, companyId, AppLocales.Normalize(locale)));

    public string ResolveLocale(string? state) =>
        AppLocales.Normalize(string.IsNullOrEmpty(state) ? null : oauthState.Validate(state)?.Locale);

    // Hard delete: removes the stored (encrypted) token with the row. Conversation links,
    // contacts and message history stay - they belong to the company, not to the connection.
    public async Task DisconnectAccountAsync(string companyId, string actorUserId, string id, CancellationToken cancellationToken = default)
    {
        var account = await db.InstagramAccounts.SingleOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Instagram account not found");

        db.InstagramAccounts.Remove(account);
        auditLog.Log(companyId, actorUserId, "instagram_account.disconnected", "InstagramAccount", id, new { account.InstagramBusinessAccountId, account.Username });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> HandleDeauthorizeAsync(string instagramUserId, CancellationToken cancellationToken = default)
    {
        var account = await db.InstagramAccounts.IgnoreQueryFilters().OrderByDescending(a => a.IsActive).FirstOrDefaultAsync(a => a.InstagramBusinessAccountId == instagramUserId || a.AppScopedUserId == instagramUserId, cancellationToken);
        if (account is null)
        {
            logger.LogWarning("Instagram deauthorize: no connected account matches user_id {UserId}", instagramUserId);
            return false;
        }

        db.InstagramAccounts.Remove(account);
        auditLog.Log(account.CompanyId, null, "instagram_account.deauthorized", "InstagramAccount", account.Id, new { account.InstagramBusinessAccountId });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> HandleDataDeletionAsync(string instagramUserId, CancellationToken cancellationToken = default)
    {
        var account = await db.InstagramAccounts.IgnoreQueryFilters().OrderByDescending(a => a.IsActive).FirstOrDefaultAsync(a => a.InstagramBusinessAccountId == instagramUserId || a.AppScopedUserId == instagramUserId, cancellationToken);
        if (account is null)
        {
            logger.LogWarning("Instagram data deletion: no connected account matches user_id {UserId}", instagramUserId);
            return false;
        }

        var links = await db.InstagramConversationLinks.Where(l => l.CompanyId == account.CompanyId).ToListAsync(cancellationToken);
        db.InstagramConversationLinks.RemoveRange(links);
        db.InstagramAccounts.Remove(account);
        auditLog.Log(account.CompanyId, null, "instagram_account.data_deleted", "InstagramAccount", account.Id,
            new { account.InstagramBusinessAccountId, ConversationLinks = links.Count });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // OAuth authorization-code flow (mirrors CalendarConnectionService.HandleCallbackAsync):
    // the user only ever authenticates on Instagram's own consent screen - no token is ever
    // typed or pasted into our app. The short-lived code from the callback is immediately
    // upgraded to a 60-day long-lived token so the connection survives without re-login;
    // InstagramTokenRefreshService keeps renewing it from then on.
    public async Task<InstagramAccountDto> HandleOAuthCallbackAsync(string code, string state, CancellationToken cancellationToken = default)
    {
        var payload = oauthState.Validate(state) ?? throw new UnauthorizedAppException("Invalid or expired state");

        var shortLived = await client.ExchangeCodeAsync(code, cancellationToken);
        var longLived = await client.ExchangeForLongLivedTokenAsync(shortLived.AccessToken, cancellationToken);
        var accountInfo = await client.GetAccountInfoAsync(longLived.AccessToken, cancellationToken);

        var account = await UpsertAccountAsync(payload.CompanyId, accountInfo, longLived.AccessToken, longLived.ExpiresAt, cancellationToken);
        return ToDto(account);
    }

    private async Task<InstagramAccount> UpsertAccountAsync(
        string companyId, InstagramUserInfo accountInfo, string accessToken, DateTime? tokenExpiresAt, CancellationToken cancellationToken)
    {
        // Two different ids: UserId (/me "user_id") is the professional account id that webhooks
        // (entry.id / recipient.id), /messages and /subscribed_apps use; Id (/me "id") is the
        // app-scoped id that never appears in webhooks. There is deliberately NO fallback from
        // UserId to Id: storing the app-scoped id as the account id is exactly what made every
        // webhook get dropped, so a missing user_id fails the connect loudly instead.
        if (string.IsNullOrWhiteSpace(accountInfo.UserId))
        {
            throw new ExternalServiceException("Instagram did not return the professional account id (user_id). Please try connecting again.");
        }

        var igUserId = accountInfo.UserId;

        // Match on the professional id, the app-scoped id, or the app-scoped id stored in the
        // old InstagramBusinessAccountId column (rows created before AppScopedUserId existed), so
        // reconnecting repairs a legacy row in place instead of leaving a stale duplicate.
        var account = await db.InstagramAccounts
            .Where(a => a.CompanyId == companyId
                && (a.InstagramBusinessAccountId == igUserId
                    || a.AppScopedUserId == accountInfo.Id
                    || a.InstagramBusinessAccountId == accountInfo.Id))
            .OrderBy(a => a.InstagramBusinessAccountId == igUserId ? 0 : 1)
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            // Only an ACTIVE connection in ANOTHER company blocks this one. Inactive rows (token expired,
            // disconnected) never do - the unique index is on active rows only. IgnoreQueryFilters because
            // the tenant filter would hide the other company; the predicate is explicit instead.
            var elsewhere = await db.InstagramAccounts.IgnoreQueryFilters()
                .AnyAsync(a => a.CompanyId != companyId && a.IsActive
                    && (a.InstagramBusinessAccountId == igUserId || a.InstagramBusinessAccountId == accountInfo.Id), cancellationToken);
            if (elsewhere)
            {
                throw ConnectedElsewhere();
            }

            account = new InstagramAccount { CompanyId = companyId };
            db.InstagramAccounts.Add(account);
        }

        account.InstagramBusinessAccountId = igUserId;
        account.AppScopedUserId = accountInfo.Id;
        account.Username = accountInfo.Username;
        account.EncryptedAccessToken = tokenCipher.Encrypt(accessToken);
        account.TokenExpiresAt = tokenExpiresAt;
        account.IsActive = true;
        account.UpdatedAt = DateTime.UtcNow;

        try
        {
            await client.SubscribeWebhookAsync(accessToken, igUserId, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            // Webhook subscription is a separate concern from "is this a valid, connectable
            // account" - GetAccountInfoAsync above already proved that. Don't let a Meta-side
            // subscription failure (app's Instagram product/webhook fields not fully configured
            // in the App Dashboard yet, transient Meta error, etc.) block saving the account; the
            // caller can retry the subscription later once the underlying issue is fixed.
            logger.LogWarning(ex, "Instagram webhook subscription failed for account {AccountId}; account will still be saved", igUserId);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is DbException { SqlState: "23505" })
        {
            // instagramBusinessAccountId is unique across all companies - an Instagram Business
            // Account can only ever belong to one company, so this is a real conflict, not a bug.
            throw ConnectedElsewhere();
        }

        return account;
    }

    private static CodedAppException ConnectedElsewhere() =>
        new("instagram_account_already_connected", "This Instagram account is currently connected to another workspace. Disconnect it there first.", 409);

    public async Task SendAsync(string companyId, SendInstagramMessageRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        var link = await db.InstagramConversationLinks
            .Where(l => l.CompanyId == companyId && l.ContactId == contact.Id)
            .OrderByDescending(l => l.LinkedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("This contact has not messaged your Instagram account yet - Instagram does not allow cold outreach");

        var account = await db.InstagramAccounts.Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No Instagram account connected. Connect Instagram in Settings first");

        var accessToken = tokenCipher.Decrypt(account.EncryptedAccessToken);

        var communication = new Communication
        {
            CompanyId = companyId,
            ContactId = contact.Id,
            Channel = CommunicationChannel.Instagram,
            Direction = CommunicationDirection.Outbound,
            Content = request.Message,
            Status = CommunicationStatus.Queued,
        };

        // Message + conversation + LastMessage* are saved by the single SaveChanges below.
        var conversation = await ConversationWriter.EnsureSavedAsync(db, uniqueViolations, () => ConversationWriter.ResolveForLinkAsync(
            db, companyId, link.ConversationId, CommunicationChannel.Instagram, account.Id, link.InstagramScopedId, contact.Id, cancellationToken), cancellationToken);
        link.ConversationId = conversation.Id;
        ConversationWriter.Record(conversation, communication);

        try
        {
            var messageId = await client.SendMessageAsync(accessToken, account.InstagramBusinessAccountId, link.InstagramScopedId, request.Message, cancellationToken);
            communication.Status = CommunicationStatus.Sent;
            communication.ProviderMessageId = messageId;
            logger.LogInformation(
                "Instagram send succeeded: contactId={ContactId} recipient={Recipient} messageId={MessageId}",
                contact.Id, link.InstagramScopedId, messageId);
        }
        catch (Exception ex)
        {
            communication.Status = CommunicationStatus.Failed;
            db.Communications.Add(communication);
            await db.SaveChangesAsync(cancellationToken);
            await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);
            if (events is not null)
            {
                await events.MessageAsync("MessageCreated", companyId, communication.Id, cancellationToken);
            }
            logger.LogInformation(ex, "Instagram send failed: contactId={ContactId} recipient={Recipient}", contact.Id, link.InstagramScopedId);
            throw ex is ExternalServiceException ese
                ? ExternalSendErrorMapper.Map("Instagram", ese)
                : new ExternalServiceException($"Failed to send Instagram message: {ex.Message}");
        }

        db.Communications.Add(communication);
        await db.SaveChangesAsync(cancellationToken);
        await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);
        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", companyId, communication.Id, cancellationToken);
        }
    }

    public Task ProcessWebhookAsync(string rawJson, CancellationToken cancellationToken = default) =>
        InboundPersistence.RunAsync(() => ProcessWebhookOnceAsync(rawJson, cancellationToken), logger, "Instagram webhook");

    // One attempt over the whole payload (one SaveChanges = one transaction). Returns false only when
    // that save hit a unique violation; nothing was written, so the retry re-processes every event
    // against fresh state and the AnyAsync fast path skips the duplicate one.
    private async Task<bool> ProcessWebhookOnceAsync(string rawJson, CancellationToken cancellationToken)
    {
        InstagramWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<InstagramWebhookPayload>(rawJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Instagram webhook payload failed to deserialize");
            return true;
        }

        if (payload?.Entry is null)
        {
            logger.LogWarning("Instagram webhook payload had no entries: {Payload}", rawJson);
            return true;
        }

        pendingEvents.Clear();
        var eventCount = 0;
        var created = new List<(Communication Communication, Contact Contact)>();
        foreach (var entry in payload.Entry)
        {
            if (entry.Messaging is null)
            {
                continue;
            }

            foreach (var messagingEvent in entry.Messaging)
            {
                eventCount++;
                var result = await ProcessMessagingEventAsync(entry.Id, messagingEvent, cancellationToken);
                if (result is not null)
                {
                    created.Add(result.Value);
                }
            }
        }

        logger.LogInformation("Instagram webhook processed {EventCount} messaging event(s)", eventCount);
        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        // Notify only after the save succeeds - see IRealtimeNotifier for the group targeting.
        foreach (var (communication, contact) in created)
        {
            await notifier.NotifyNewCommunicationAsync(communication.CompanyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);

            await notifications.NotifyInboundMessageAsync(communication, cancellationToken);

            if (events is not null)
            {
                await events.MessageAsync("MessageCreated", communication.CompanyId, communication.Id, cancellationToken);
            }
        }

        await QueueProfileFetchForNewThreadsAsync(created);

        if (events is not null)
        {
            foreach (var (name, companyId, messageId) in pendingEvents)
            {
                if (name == "ReactionChanged")
                {
                    await events.ReactionsAsync(companyId, messageId, cancellationToken);
                }
                else
                {
                    await events.MessageAsync(name, companyId, messageId, cancellationToken);
                }
            }
        }

        return true;
    }

    private readonly List<(string Name, string CompanyId, string MessageId)> pendingEvents = [];

    // Edit / delete (unsend) / reaction by the customer on a message we already stored. Looked up by the
    // provider's message id within this company's Instagram conversations; anything unknown is ignored.
    private async Task ProcessMessageChangeAsync(InstagramAccount account, InstagramMessagingEvent messagingEvent, CancellationToken cancellationToken)
    {
        var mid = messagingEvent.MessageEdit?.Mid ?? messagingEvent.Reaction?.Mid ?? messagingEvent.Message?.Mid;
        if (string.IsNullOrEmpty(mid))
        {
            return;
        }

        var message = await db.Communications.IgnoreQueryFilters().FirstOrDefaultAsync(
            m => m.CompanyId == account.CompanyId && m.Channel == CommunicationChannel.Instagram && m.ProviderMessageId == mid, cancellationToken);
        if (message is null)
        {
            logger.LogInformation("Instagram webhook: change for unknown message {Mid}; ignoring", mid);
            return;
        }

        if (messagingEvent.MessageEdit is { } edit && edit.Text is not null)
        {
            if (message.Content != edit.Text && message.DeletedAt is null)
            {
                db.CommunicationEdits.Add(new CommunicationEdit { CompanyId = account.CompanyId, CommunicationId = message.Id, PreviousContent = message.Content });
                message.Content = edit.Text;
                message.EditedAt = DateTime.UtcNow;
                var conversation = await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == message.ConversationId && c.CompanyId == account.CompanyId, cancellationToken);
                if (conversation?.LastMessageId == message.Id)
                {
                    conversation.LastMessagePreview = InboundMessagePreview.Truncate(edit.Text);
                }

                pendingEvents.Add(("MessageUpdated", account.CompanyId, message.Id));
            }
        }
        else if (messagingEvent.Message?.IsDeleted == true)
        {
            if (message.DeletedAt is null)
            {
                message.DeletedAt = DateTime.UtcNow;
                message.DeletedScope = DeletedScope.Everyone;
                message.IsPinned = false;
                pendingEvents.Add(("MessageDeleted", account.CompanyId, message.Id));
            }
        }
        else if (messagingEvent.Reaction is { } reaction)
        {
            var sender = messagingEvent.Sender.Id;
            var existing = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.ExternalSenderId == sender).ToListAsync(cancellationToken);
            db.MessageReactions.RemoveRange(existing);
            if (reaction.Action == "react")
            {
                // emoji is the unicode character; some payloads only carry the named reaction ("love").
                var emoji = reaction.Emoji ?? reaction.Reaction;
                if (!string.IsNullOrEmpty(emoji))
                {
                    db.MessageReactions.Add(new MessageReaction { CompanyId = account.CompanyId, CommunicationId = message.Id, ExternalSenderId = sender, Emoji = emoji });
                }
            }

            pendingEvents.Add(("ReactionChanged", account.CompanyId, message.Id));
        }
    }

    public async Task<IReadOnlyList<InstagramConversationLinkDto>> ListConversationLinksAsync(string companyId, bool? onlyUnlinked, CancellationToken cancellationToken = default)
    {
        var query = db.InstagramConversationLinks.Where(l => l.CompanyId == companyId);
        if (onlyUnlinked == true)
        {
            query = query.Where(l => l.ContactId == null);
        }

        var links = await query.OrderByDescending(l => l.CreatedAt).ToListAsync(cancellationToken);
        return links.Select(ToDto).ToList();
    }

    public async Task<InstagramConversationLinkDto> LinkConversationToContactAsync(string companyId, string conversationLinkId, LinkInstagramConversationToContactRequest request, CancellationToken cancellationToken = default)
    {
        var link = await db.InstagramConversationLinks.SingleOrDefaultAsync(l => l.Id == conversationLinkId && l.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Instagram conversation link not found");

        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        await ConversationWriter.LinkContactAsync(db, companyId, link.ConversationId, contact.Id, cancellationToken);
        link.ContactId = contact.Id;
        link.LinkMethod = InstagramLinkMethod.ManuallyLinked;
        link.LinkedAt = DateTime.UtcNow;

        // Messages that arrived while the conversation had no Contact only got stored as
        // LastMessagePreview (Communication.ContactId is required by the schema - see the field's
        // doc comment). Now that we have a Contact, turn that preview into real history instead of
        // silently dropping it from the conversation the moment it's linked.
        Communication? backfilled = null;
        if (!string.IsNullOrEmpty(link.LastMessagePreview))
        {
            backfilled = new Communication
            {
                CompanyId = companyId,
                ContactId = contact.Id,
                Channel = CommunicationChannel.Instagram,
                Direction = CommunicationDirection.Inbound,
                Content = link.LastMessagePreview,
                Status = CommunicationStatus.Received,
                Timestamp = link.LinkedAt.Value,
                SenderExternalId = link.InstagramScopedId,
            };
            db.Communications.Add(backfilled);

            var accountId = await ConversationWriter.OldestActiveInstagramAccountIdAsync(db, companyId, cancellationToken);
            var conversation = await ConversationWriter.ResolveForLinkAsync(
                db, companyId, link.ConversationId, CommunicationChannel.Instagram, accountId, link.InstagramScopedId, contact.Id, cancellationToken);
            link.ConversationId = conversation.Id;
            ConversationWriter.Record(conversation, backfilled);
            link.LastMessagePreview = null;
        }

        await db.SaveChangesAsync(cancellationToken);

        if (backfilled is not null)
        {
            await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, CommunicationDtoMapper.ToDto(backfilled, contact), cancellationToken);
            if (events is not null)
            {
                await events.MessageAsync("MessageCreated", companyId, backfilled.Id, cancellationToken);
            }
        }

        return ToDto(link);
    }

    private async Task<(Communication Communication, Contact Contact)?> ProcessMessagingEventAsync(string entryId, InstagramMessagingEvent messagingEvent, CancellationToken cancellationToken)
    {
        // entry.id is always OUR Instagram professional account (for inbound messages and for
        // echoes alike - recipient.id is only our account on inbound ones, on an echo it is the
        // customer). It is how we resolve which tenant this webhook call belongs to (a single
        // shared /webhooks/instagram endpoint serves every company, unlike Telegram's per-account
        // webhook secret). recipient.id is only a fallback for payloads without an entry id.
        var accountId = string.IsNullOrEmpty(entryId) ? messagingEvent.Recipient.Id : entryId;
        var account = await db.InstagramAccounts.SingleOrDefaultAsync(
            a => a.InstagramBusinessAccountId == accountId && a.IsActive, cancellationToken);
        if (account is null)
        {
            if (string.IsNullOrEmpty(accountId))
            {
                // Neither entry.id nor recipient.id present: the payload is malformed.
                logger.LogWarning("Instagram webhook: event has no entry.id or recipient.id; dropping event");
            }
            else
            {
                // Expected and harmless: Meta also delivers events for other accounts authorized
                // on the app (e.g. the test account that sent the DM) which are not connected here.
                logger.LogDebug("Instagram webhook: no active InstagramAccount matches entry.id {AccountId}; dropping event", accountId);
            }

            return null;
        }

        var message = messagingEvent.Message;
        var senderId = messagingEvent.Sender.Id;

        // Echo = a message sent BY our account (sender.id is our account, recipient.id the
        // customer). Messages sent through this app are already stored in SendAsync, so storing
        // the echo again would duplicate it, and treating its "sender" as a customer would create
        // a bogus contact for our own account.
        if (message?.IsEcho == true || senderId == account.InstagramBusinessAccountId)
        {
            logger.LogInformation("Instagram webhook: ignoring echo of our own message {Mid}", message?.Mid);
            return null;
        }

        // Customer-side changes to a message that already exists in the CRM.
        if (messagingEvent.MessageEdit is not null || messagingEvent.Reaction is not null || message?.IsDeleted == true)
        {
            await ProcessMessageChangeAsync(account, messagingEvent, cancellationToken);
            return null;
        }

        if (message is null || (string.IsNullOrEmpty(message.Text) && message.Attachments is not { Count: > 0 }))
        {
            logger.LogInformation("Instagram webhook: messaging event for sender {SenderId} had no text; skipping", senderId);
            return null;
        }

        // Local first: an earlier event in the SAME payload may have created this link (unsaved).
        var link = db.InstagramConversationLinks.Local.FirstOrDefault(l => l.CompanyId == account.CompanyId && l.InstagramScopedId == senderId)
            ?? await db.InstagramConversationLinks.SingleOrDefaultAsync(
            l => l.CompanyId == account.CompanyId && l.InstagramScopedId == senderId, cancellationToken);

        if (link is null)
        {
            link = new InstagramConversationLink { CompanyId = account.CompanyId, InstagramScopedId = senderId };
            db.InstagramConversationLinks.Add(link);
            logger.LogInformation(
                "Instagram webhook: created conversation link for company {CompanyId}, sender {SenderId}",
                account.CompanyId, senderId);
        }

        var alreadyProcessed = await db.Communications.AnyAsync(c => c.ProviderMessageId == message.Mid, cancellationToken);
        if (alreadyProcessed)
        {
            logger.LogInformation("Instagram webhook: message {Mid} already processed; skipping", message.Mid);
            return null;
        }

        Contact contact;
        if (link.ContactId is null)
        {
            // No Contact is linked to this conversation yet - rather than dropping the message
            // (previously only link.LastMessagePreview was updated and it never reached
            // /communications), create a Contact so the conversation shows up immediately and
            // nothing is lost while waiting for a manual link.
            contact = CreateAutoContact(account.CompanyId, link);
            db.Contacts.Add(contact);
            await AutoLeadDeals.AddForNewContactAsync(db, account.CompanyId, contact, cancellationToken);
            link.ContactId = contact.Id;
            link.LinkMethod = InstagramLinkMethod.AutoCreated;
            link.LinkedAt = DateTime.UtcNow;
            logger.LogInformation(
                "Instagram webhook: auto-created contact {ContactId} for sender {SenderId}", contact.Id, senderId);
        }
        else
        {
            // Local first: an earlier event in the SAME payload may have auto-created this contact (unsaved).
            var existingContact = db.Contacts.Local.FirstOrDefault(c => c.Id == link.ContactId)
                ?? await db.Contacts.SingleOrDefaultAsync(c => c.Id == link.ContactId, cancellationToken);
            if (existingContact is null)
            {
                logger.LogWarning("Instagram webhook: link {LinkId} points at a missing contact {ContactId}; dropping event", link.Id, link.ContactId);
                return null;
            }
            contact = existingContact;
        }

        var communication = new Communication
        {
            CompanyId = account.CompanyId,
            ContactId = link.ContactId,
            Channel = CommunicationChannel.Instagram,
            Direction = CommunicationDirection.Inbound,
            Content = message.Text ?? string.Empty,
            ProviderMessageId = message.Mid,
            Status = CommunicationStatus.Received,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(messagingEvent.Timestamp).UtcDateTime,
            SenderExternalId = senderId,
        };
        await AttachMediaAsync(account, message, communication, cancellationToken);
        db.Communications.Add(communication);

        // Same unit of work as the message: conversation (on the account that received it) + LastMessage*.
        var conversation = await ConversationWriter.FindOrAddAsync(
            db, account.CompanyId, CommunicationChannel.Instagram, account.Id, senderId, contact.Id, adoptLegacy: false, cancellationToken);
        link.ConversationId = conversation.Id;
        ConversationWriter.Record(conversation, communication);
        logger.LogInformation(
            "Instagram webhook: saved inbound communication {Mid} for contact {ContactId}", message.Mid, link.ContactId);

        return (communication, contact);
    }

    // Customer attachments: files are copied into our storage (the CDN links expire); shared posts / reels / story
    // mentions have nothing to download and become link cards.
    private async Task AttachMediaAsync(InstagramAccount account, InstagramMessage message, Communication communication, CancellationToken cancellationToken)
    {
        if (media is null || message.Attachments is not { Count: > 0 })
        {
            return;
        }

        foreach (var attachment in message.Attachments)
        {
            var url = attachment.Payload?.Url;
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var type = attachment.Type switch
            {
                "image" => MessageAttachmentType.Image,
                "video" => MessageAttachmentType.Video,
                "audio" => MessageAttachmentType.Audio,
                "file" => MessageAttachmentType.File,
                _ => MessageAttachmentType.Link,
            };

            if (type == MessageAttachmentType.Link)
            {
                communication.Attachments.Add(media.Link(account.CompanyId, url, attachment.Payload?.Title ?? attachment.Type));
                continue;
            }

            (byte[] Content, string MimeType)? file = downloader is null ? null : await downloader.DownloadFileAsync(url, 25L * 1024 * 1024, cancellationToken);
            communication.Attachments.Add(await media.SaveAsync(account.CompanyId, type, file?.Content, file?.MimeType ?? DefaultMime(type), null, null, null, null, null, cancellationToken));
        }
    }

    private static string DefaultMime(MessageAttachmentType type) => type switch
    {
        MessageAttachmentType.Image => "image/jpeg",
        MessageAttachmentType.Video => "video/mp4",
        MessageAttachmentType.Audio => "audio/mp4",
        _ => "application/octet-stream",
    };

    // The webhook carries no sender name, so a new thread starts as "Instagram <id>". Fetch the real profile
    // right away in the background (not inline: a slow profile API must not hold up the next inbound message).
    // ProfileRefreshService publishes ContactProfileUpdated once it lands; if this item is lost (restart) the
    // periodic ProfileRefreshHostedService still picks the thread up.
    private async Task QueueProfileFetchForNewThreadsAsync(IEnumerable<(Communication Communication, Contact Contact)> created)
    {
        if (backgroundQueue is null)
        {
            return;
        }

        // New threads, and threads whose profile was fetched over an hour ago: the customer may have changed
        // their photo or name since (a first message is often sent before a photo is set).
        var staleBefore = DateTime.UtcNow - ProfileRefreshService.RefreshOnMessageAfter;
        var threads = created
            .Select(c => c.Communication.Conversation)
            .Where(c => c is not null
                && (c.ProfileFetchedAt is null || c.ProfileFetchedAt < staleBefore)
                && (c.ProfileNextAttemptAt is null || c.ProfileNextAttemptAt <= DateTime.UtcNow))
            .Select(c => (c!.CompanyId, c.Id))
            .Distinct()
            .ToList();

        foreach (var (companyId, conversationId) in threads)
        {
            await backgroundQueue.QueueAsync((services, ct) => new ValueTask(
                services.GetRequiredService<IProfileRefreshService>()
                    .RefreshIfStaleAsync(companyId, conversationId, ProfileRefreshService.RefreshOnMessageAfter, ct)));
        }
    }

    private static Contact CreateAutoContact(string companyId, InstagramConversationLink link) => new()
    {
        CompanyId = companyId,
        NameSource = NameSource.Auto,
        FirstName = !string.IsNullOrWhiteSpace(link.InstagramUsername)
            ? $"@{link.InstagramUsername}"
            : $"Instagram {link.InstagramScopedId}",
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static InstagramAccountDto ToDto(InstagramAccount a) => new(
        a.Id, a.CompanyId, a.InstagramBusinessAccountId, a.Username, a.IsActive, a.TokenExpiresAt, a.CreatedAt);

    private static InstagramConversationLinkDto ToDto(InstagramConversationLink l) => new(
        l.Id, l.CompanyId, l.ContactId, l.InstagramScopedId, l.InstagramUsername, l.LinkMethod, l.LinkedAt, l.LastMessagePreview, l.CreatedAt);
}
