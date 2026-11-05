using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class WhatsAppService(
    IAppDbContext db,
    IWhatsAppClient client,
    ITokenCipher tokenCipher,
    IRealtimeNotifier notifier,
    IAuditLogService auditLog,
    INotificationService notifications,
    ILogger<WhatsAppService> logger,
    IUniqueViolationDetector uniqueViolations,
    IChatEventPublisher? events = null,
    IInboundMediaStore? media = null) : IWhatsAppService
{
    public async Task<IReadOnlyList<WhatsAppAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var accounts = await db.WhatsAppAccounts.Where(a => a.CompanyId == companyId).ToListAsync(cancellationToken);
        return accounts.Select(ToDto).ToList();
    }

    // Hard delete (matches Instagram): removes the stored encrypted token and frees the globally
    // unique PhoneNumberId so the number can be connected again, by this or another company.
    // Contacts and Communications belong to the company, not to the connection, and nothing
    // references the account row, so message history is untouched.
    public async Task RemoveAccountAsync(string companyId, string actorUserId, string id, CancellationToken cancellationToken = default)
    {
        var account = await db.WhatsAppAccounts.SingleOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("WhatsApp account not found");

        // Best-effort: stop Meta from delivering this WABA's webhooks to us - but only when no
        // other connected number shares the WABA, otherwise we'd silence the sibling number too.
        // A failure here (token already revoked, Meta down, key rotated) must never block the
        // disconnect itself.
        var wabaStillInUse = await db.WhatsAppAccounts.AnyAsync(a => a.WabaId == account.WabaId && a.Id != account.Id, cancellationToken);
        if (!wabaStillInUse)
        {
            try
            {
                await client.UnsubscribeWebhookAsync(tokenCipher.Decrypt(account.EncryptedAccessToken), account.WabaId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "WhatsApp webhook unsubscribe failed for WABA {WabaId}; removing the account anyway", account.WabaId);
            }
        }

        db.WhatsAppAccounts.Remove(account);
        auditLog.Log(companyId, actorUserId, "whatsapp_account.disconnected", "WhatsAppAccount", id, new { account.PhoneNumberId, account.WabaId });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SendAsync(string companyId, SendWhatsAppRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        if (string.IsNullOrWhiteSpace(contact.Phone))
        {
            throw new BadRequestException("Contact has no phone number");
        }

        var to = WhatsAppPhoneNumberNormalizer.NormalizeForWhatsApp(contact.Phone);

        var account = await db.WhatsAppAccounts.Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No WhatsApp account connected. Connect WhatsApp Business in Settings first");

        var accessToken = tokenCipher.Decrypt(account.EncryptedAccessToken);

        var communication = new Communication
        {
            CompanyId = companyId,
            ContactId = contact.Id,
            Channel = CommunicationChannel.Whatsapp,
            Direction = CommunicationDirection.Outbound,
            Content = request.Message,
            Status = CommunicationStatus.Queued,
        };

        // Thread = the canonical phone number; a contact's backfilled ('legacy' account) conversation is reused.
        var conversation = await ConversationWriter.EnsureSavedAsync(db, uniqueViolations, () => ConversationWriter.FindOrAddAsync(
            db, companyId, CommunicationChannel.Whatsapp, account.Id, to, contact.Id, adoptLegacy: true, cancellationToken), cancellationToken);
        ConversationWriter.Record(conversation, communication);

        try
        {
            var messageId = await client.SendTextMessageAsync(account.PhoneNumberId, accessToken, to, request.Message, cancellationToken);
            communication.Status = CommunicationStatus.Sent;
            communication.ProviderMessageId = messageId;
            logger.LogInformation(
                "WhatsApp send succeeded: contactId={ContactId} to={To} messageId={MessageId}",
                contact.Id, MaskPhone(to), messageId);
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
            logger.LogInformation(ex, "WhatsApp send failed: contactId={ContactId} to={To}", contact.Id, MaskPhone(to));
            throw ex is ExternalServiceException ese
                ? ExternalSendErrorMapper.Map("WhatsApp", ese)
                : new ExternalServiceException($"Failed to send WhatsApp message: {ex.Message}");
        }

        db.Communications.Add(communication);
        await db.SaveChangesAsync(cancellationToken);
        await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);
        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", companyId, communication.Id, cancellationToken);
        }
    }

    // Phones are stored free-form (+992/992/00992/local variants), so exact SQL equality misses
    // matches and creates duplicate contacts. Project just (Id, Phone) for the company's contacts
    // and compare canonical forms on both sides in memory; the oldest match wins so inbound
    // messages keep landing on the same contact even where variant duplicates already exist.
    // TODO: persist a normalized phone column + index to avoid this per-message scan.
    private async Task<Contact?> FindContactByPhoneAsync(string companyId, string phone, CancellationToken cancellationToken)
    {
        var target = WhatsAppPhoneNumberNormalizer.NormalizeForMatching(phone);
        if (target.Length == 0)
        {
            return null;
        }

        var candidates = await db.Contacts
            .Where(c => c.CompanyId == companyId && c.Phone != null && c.Phone != string.Empty)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Phone })
            .ToListAsync(cancellationToken);

        var match = candidates.FirstOrDefault(c => WhatsAppPhoneNumberNormalizer.NormalizeForMatching(c.Phone) == target);
        return match is null
            ? null
            : await db.Contacts.SingleOrDefaultAsync(c => c.Id == match.Id && c.CompanyId == companyId, cancellationToken);
    }

    public Task ProcessIncomingMessageAsync(IncomingWhatsAppMessage message, CancellationToken cancellationToken = default) =>
        InboundPersistence.RunAsync(() => ProcessIncomingMessageOnceAsync(message, cancellationToken), logger, "WhatsApp webhook");

    // One attempt; false only when the save hit a unique violation (see InboundPersistence).
    private async Task<bool> ProcessIncomingMessageOnceAsync(IncomingWhatsAppMessage message, CancellationToken cancellationToken)
    {
        var alreadyProcessed = await db.Communications.AnyAsync(c => c.ProviderMessageId == message.ProviderMessageId, cancellationToken);
        if (alreadyProcessed)
        {
            return true;
        }

        var account = await db.WhatsAppAccounts.SingleOrDefaultAsync(a => a.PhoneNumberId == message.PhoneNumberId, cancellationToken);
        if (account is null)
        {
            return true;
        }

        var contact = await FindContactByPhoneAsync(account.CompanyId, message.From, cancellationToken);
        if (contact is null)
        {
            contact = new Contact
            {
                CompanyId = account.CompanyId, FirstName = message.ProfileName ?? message.From, Phone = message.From, NameSource = NameSource.Auto,
            };
            db.Contacts.Add(contact);
        }
        else if (contact.NameSource == NameSource.Auto && !string.IsNullOrWhiteSpace(message.ProfileName) && contact.FirstName != message.ProfileName)
        {
            // The system chose this name (e.g. the bare phone number): follow what the customer calls themselves.
            contact.FirstName = message.ProfileName;
            contact.LastName = null;
        }

        var communication = new Communication
        {
            CompanyId = account.CompanyId,
            ContactId = contact.Id,
            Channel = CommunicationChannel.Whatsapp,
            Direction = CommunicationDirection.Inbound,
            Content = message.Text,
            ProviderMessageId = message.ProviderMessageId,
            Status = CommunicationStatus.Received,
            Timestamp = message.Timestamp,
            SenderExternalId = message.From,
        };
        await AttachMediaAsync(account, message, communication, cancellationToken);
        db.Communications.Add(communication);

        var conversation = await ConversationWriter.FindOrAddAsync(
            db, account.CompanyId, CommunicationChannel.Whatsapp, account.Id,
            WhatsAppPhoneNumberNormalizer.NormalizeForMatching(message.From), contact.Id, adoptLegacy: true, cancellationToken);
        if (!string.IsNullOrWhiteSpace(message.ProfileName))
        {
            conversation.ExternalDisplayName = message.ProfileName;
            conversation.ProfileFetchedAt = DateTime.UtcNow;
        }

        ConversationWriter.Record(conversation, communication);

        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        await notifier.NotifyNewCommunicationAsync(account.CompanyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);

        if (contact.OwnerId is not null)
        {
            var contactName = $"{contact.FirstName} {contact.LastName}".Trim();
            await notifications.NotifyAsync(account.CompanyId, contact.OwnerId, NotificationType.NewMessage,
                "New WhatsApp message", $"{contactName}: {InboundMessagePreview.Truncate(message.Text)}", "Contact", contact.Id, cancellationToken);
        }

        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", account.CompanyId, communication.Id, cancellationToken);
        }

        return true;
    }

    // Media id -> download with the account token -> our storage. Meta media ids expire (about 30 days) and download
    // URLs within minutes, so this runs as part of processing the webhook.
    private async Task AttachMediaAsync(WhatsAppAccount account, IncomingWhatsAppMessage message, Communication communication, CancellationToken cancellationToken)
    {
        if (media is null || message.Media is not { } item)
        {
            return;
        }

        var type = item.Type switch
        {
            "image" => MessageAttachmentType.Image,
            "video" => MessageAttachmentType.Video,
            "audio" => item.IsVoice ? MessageAttachmentType.Voice : MessageAttachmentType.Audio,
            "sticker" => MessageAttachmentType.Sticker,
            _ => MessageAttachmentType.File,
        };

        (byte[] Content, string MimeType)? file = null;
        try
        {
            file = await client.DownloadMediaAsync(tokenCipher.Decrypt(account.EncryptedAccessToken), item.MediaId, 100L * 1024 * 1024, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            logger.LogInformation(ex, "WhatsApp media download failed (type {Type})", item.Type);
        }

        communication.Attachments.Add(await media.SaveAsync(account.CompanyId, type, file?.Content, file?.MimeType ?? item.MimeType ?? "application/octet-stream",
            item.FileName, null, null, null, item.MediaId, cancellationToken));
    }

    public Task ProcessIncomingReactionAsync(IncomingWhatsAppReaction reaction, CancellationToken cancellationToken = default) =>
        InboundPersistence.RunAsync(() => ProcessIncomingReactionOnceAsync(reaction, cancellationToken), logger, "WhatsApp reaction");

    // The customer reacted to / un-reacted from one of the messages in the thread: their previous reaction is replaced.
    private async Task<bool> ProcessIncomingReactionOnceAsync(IncomingWhatsAppReaction reaction, CancellationToken cancellationToken)
    {
        var account = await db.WhatsAppAccounts.IgnoreQueryFilters().FirstOrDefaultAsync(a => a.PhoneNumberId == reaction.PhoneNumberId, cancellationToken);
        if (account is null)
        {
            return true;
        }

        var message = await db.Communications.IgnoreQueryFilters().FirstOrDefaultAsync(
            m => m.CompanyId == account.CompanyId && m.Channel == CommunicationChannel.Whatsapp && m.ProviderMessageId == reaction.TargetProviderMessageId, cancellationToken);
        if (message is null)
        {
            return true;
        }

        var existing = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.ExternalSenderId == reaction.From).ToListAsync(cancellationToken);
        db.MessageReactions.RemoveRange(existing);
        if (!string.IsNullOrEmpty(reaction.Emoji))
        {
            db.MessageReactions.Add(new MessageReaction { CompanyId = account.CompanyId, CommunicationId = message.Id, ExternalSenderId = reaction.From, Emoji = reaction.Emoji });
        }

        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        if (events is not null)
        {
            await events.ReactionsAsync(account.CompanyId, message.Id, cancellationToken);
        }

        return true;
    }

    public async Task<WhatsAppSendResult> SendPlatformTextMessageAsync(string actorUserId, SendPlatformWhatsAppTextRequest request, CancellationToken cancellationToken = default)
    {
        await EnsurePlatformAdminAsync(actorUserId, cancellationToken);
        var to = WhatsAppPhoneNumberNormalizer.NormalizeForWhatsApp(request.To);

        try
        {
            var messageId = await client.SendPlatformTextMessageAsync(to, request.Message, cancellationToken);
            logger.LogInformation("Platform WhatsApp text send succeeded: to={To} messageId={MessageId}", MaskPhone(to), messageId);
            return new WhatsAppSendResult(true, messageId);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Platform WhatsApp text send failed: to={To}", MaskPhone(to));
            throw ex is ExternalServiceException ese
                ? ExternalSendErrorMapper.Map("WhatsApp", ese)
                : new ExternalServiceException($"Failed to send WhatsApp message: {ex.Message}");
        }
    }

    public async Task<WhatsAppSendResult> SendPlatformTemplateMessageAsync(string actorUserId, SendPlatformWhatsAppTemplateRequest request, CancellationToken cancellationToken = default)
    {
        await EnsurePlatformAdminAsync(actorUserId, cancellationToken);
        var to = WhatsAppPhoneNumberNormalizer.NormalizeForWhatsApp(request.To);

        try
        {
            var messageId = await client.SendPlatformTemplateMessageAsync(to, request.TemplateName, request.LanguageCode, cancellationToken);
            logger.LogInformation("Platform WhatsApp template send succeeded: to={To} template={TemplateName} messageId={MessageId}", MaskPhone(to), request.TemplateName, messageId);
            return new WhatsAppSendResult(true, messageId);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Platform WhatsApp template send failed: to={To} template={TemplateName}", MaskPhone(to), request.TemplateName);
            throw ex is ExternalServiceException ese
                ? ExternalSendErrorMapper.Map("WhatsApp", ese)
                : new ExternalServiceException($"Failed to send WhatsApp message: {ex.Message}");
        }
    }

    // Keeps the country code and last 2 digits visible for debugging, masks the rest - phone
    // numbers are PII and Information-level logs are not access-restricted like the audit log.
    private static string MaskPhone(string phone)
    {
        if (string.IsNullOrEmpty(phone) || phone.Length <= 5)
        {
            return "***";
        }

        return $"{phone[..3]}***{phone[^2..]}";
    }

    // Looked up fresh from the DB rather than carried on the JWT/ICurrentUserContext - same
    // reasoning and pattern as SubscriptionPlanService.EnsurePlatformAdminAsync. Platform-mode
    // sends use the platform's own WhatsApp number, not a tenant's, so tenant RBAC roles
    // (even Owner/Admin) are not sufficient on their own.
    private async Task EnsurePlatformAdminAsync(string actorUserId, CancellationToken cancellationToken)
    {
        var isPlatformAdmin = await db.Users.Where(u => u.Id == actorUserId).Select(u => u.IsPlatformAdmin).SingleOrDefaultAsync(cancellationToken);
        if (!isPlatformAdmin)
        {
            throw new ForbiddenException("Only platform admins can send platform-mode WhatsApp messages");
        }
    }

    // Shared with WhatsAppOnboardingService so the account shape the API returns has one definition.
    internal static WhatsAppAccountDto ToDto(WhatsAppAccount a) => new(
        a.Id, a.CompanyId, a.PhoneNumberId, a.WabaId, a.VerifiedName, a.DisplayPhoneNumber, a.IsActive, a.IsOnBizApp,
        a.ConnectionStatus, a.HistorySyncStatus, a.OnboardedAt, a.TokenExpiresAt, a.CreatedAt);
}
