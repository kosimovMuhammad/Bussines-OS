using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public record EmailSyncResultDto(int Connections, int NewMessages, IReadOnlyList<EmailSyncConnectionStatusDto> Statuses);

public record EmailSyncConnectionStatusDto(string ConnectionId, string Provider, DateTime? SyncedAt, string? Error);

public interface IEmailSyncService
{
    // Every connected Gmail/Outlook account of every company (the background job).
    Task<int> SyncAllAsync(CancellationToken cancellationToken = default);

    // One company, on demand (POST /email/sync) - also the way to test the flow without waiting for the job.
    Task<EmailSyncResultDto> SyncCompanyAsync(string companyId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EmailSyncConnectionStatusDto>> GetStatusAsync(string companyId, CancellationToken cancellationToken = default);
}

// Pulls received mail from the connected mailboxes into Conversations.
//
//   Grouping : one conversation per correspondent address on a connected mailbox (the same key outbound sends use, so an
//              answer lands in the conversation you wrote in). Inside it, In-Reply-To / References are matched against the
//              Message-IDs of earlier mails to link the reply (ReplyToCommunicationId).
//   Contacts : matched on the sender address within the company; unknown senders become auto-created contacts (NameSource.Auto).
//   Bodies   : plain text goes to Content ("subject\n\ntext"), the HTML is sanitized (EmailBodySanitizer) into HtmlBody,
//              attachments are copied into our storage.
//   Runs without a request/tenant: explicit CompanyId + IgnoreQueryFilters everywhere. One bad mail never stops the rest;
//   a revoked token ends the run for that mailbox with a "reconnect_required" status, never a crash.
public class EmailSyncService(
    IAppDbContext db,
    IEnumerable<IEmailInboxClient> clients,
    ITokenCipher tokenCipher,
    IInboundMediaStore media,
    IRealtimeNotifier notifier,
    INotificationService notifications,
    IUniqueViolationDetector uniqueViolations,
    ILogger<EmailSyncService> logger,
    IChatEventPublisher? events = null) : IEmailSyncService
{
    private const int BatchSize = 50;
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(5);

    public async Task<int> SyncAllAsync(CancellationToken cancellationToken = default)
    {
        var ids = await db.OAuthConnections.IgnoreQueryFilters()
            .Where(c => c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft)
            .Select(c => c.Id).ToListAsync(cancellationToken);
        var total = 0;
        foreach (var id in ids)
        {
            total += await SyncConnectionAsync(id, cancellationToken);
        }

        return total;
    }

    public async Task<EmailSyncResultDto> SyncCompanyAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var ids = await db.OAuthConnections.IgnoreQueryFilters()
            .Where(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft))
            .Select(c => c.Id).ToListAsync(cancellationToken);
        var total = 0;
        foreach (var id in ids)
        {
            total += await SyncConnectionAsync(id, cancellationToken);
        }

        return new EmailSyncResultDto(ids.Count, total, await GetStatusAsync(companyId, cancellationToken));
    }

    public async Task<IReadOnlyList<EmailSyncConnectionStatusDto>> GetStatusAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var rows = await db.OAuthConnections.IgnoreQueryFilters()
            .Where(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft))
            .OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken);
        return rows.Select(c => new EmailSyncConnectionStatusDto(c.Id, c.Provider.ToString(), c.EmailSyncedAt, c.EmailSyncError)).ToList();
    }

    // Returns how many NEW messages were stored. Never throws for provider problems.
    private async Task<int> SyncConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var connection = await db.OAuthConnections.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken);
        var client = connection is null ? null : clients.FirstOrDefault(c => c.Provider == connection.Provider);
        if (connection is null || client is null)
        {
            return 0;
        }

        try
        {
            var accessToken = await EnsureAccessTokenAsync(connection, client, cancellationToken);
            var page = await client.SyncAsync(accessToken, connection.EmailSyncCursor, BatchSize, cancellationToken);

            var stored = 0;
            foreach (var mail in page.Messages)
            {
                try
                {
                    if (await ProcessAsync(connection, mail, cancellationToken))
                    {
                        stored++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Never log subject/body/address. The mail is skipped, the rest of the batch continues.
                    logger.LogWarning(ex, "Inbound email {ProviderMessageId} could not be stored; skipping", mail.ProviderMessageId);
                    db.ChangeTracker.Clear();
                    connection = await db.OAuthConnections.IgnoreQueryFilters().FirstAsync(c => c.Id == connectionId, cancellationToken);
                }
            }

            connection.EmailSyncCursor = page.NextCursor;
            connection.EmailSyncedAt = DateTime.UtcNow;
            connection.EmailSyncError = null;
            await db.SaveChangesAsync(cancellationToken);
            return stored;
        }
        catch (ExternalServiceException ex)
        {
            // 401/403/invalid_grant: the user must reconnect; anything else is transient and retried on the next tick.
            connection.EmailSyncError = ex.ProviderStatusCode is 401 or 403 ? "reconnect_required" : ex.IsTimeout ? "provider_unavailable" : ex.ProviderStatusCode == 429 ? "rate_limited" : "provider_error";
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Email sync for connection {ConnectionId} failed: {Error}", connectionId, connection.EmailSyncError);
            return 0;
        }
    }

    private async Task<string> EnsureAccessTokenAsync(OAuthConnection connection, IEmailInboxClient client, CancellationToken cancellationToken)
    {
        if (connection.ExpiresAt is { } expires && expires - DateTime.UtcNow < RefreshSkew && !string.IsNullOrEmpty(connection.EncryptedRefreshToken))
        {
            var refreshed = await client.RefreshAsync(tokenCipher.Decrypt(connection.EncryptedRefreshToken), cancellationToken);
            connection.EncryptedAccessToken = tokenCipher.Encrypt(refreshed.AccessToken);
            connection.ExpiresAt = refreshed.ExpiresAt;
            if (!string.IsNullOrEmpty(refreshed.RefreshToken))
            {
                connection.EncryptedRefreshToken = tokenCipher.Encrypt(refreshed.RefreshToken);
            }

            connection.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }

        return tokenCipher.Decrypt(connection.EncryptedAccessToken);
    }

    // One mail = one unit of work (retried once on a unique violation, like every inbound path).
    private async Task<bool> ProcessAsync(OAuthConnection connection, InboundEmail mail, CancellationToken cancellationToken)
    {
        var companyId = connection.CompanyId;

        for (var attempt = 1; ; attempt++)
        {
            if (await db.Communications.IgnoreQueryFilters().AnyAsync(
                    m => m.CompanyId == companyId && m.Channel == CommunicationChannel.Email && m.ProviderMessageId == mail.ProviderMessageId, cancellationToken))
            {
                return false;
            }

            var contact = await db.Contacts.IgnoreQueryFilters().Where(c => c.CompanyId == companyId && c.Email != null && c.Email.ToLower() == mail.FromEmail)
                .OrderBy(c => c.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            if (contact is null)
            {
                contact = new Contact
                {
                    CompanyId = companyId, Email = mail.FromEmail, NameSource = NameSource.Auto,
                    FirstName = !string.IsNullOrWhiteSpace(mail.FromName) ? mail.FromName.Trim() : mail.FromEmail.Split('@')[0],
                };
                db.Contacts.Add(contact);
            }

            var conversation = await ConversationWriter.FindOrAddAsync(
                db, companyId, CommunicationChannel.Email, connection.Id, mail.FromEmail, contact.Id, adoptLegacy: true, cancellationToken);

            var references = new List<string>();
            if (!string.IsNullOrWhiteSpace(mail.InReplyTo))
            {
                references.Add(mail.InReplyTo);
            }

            references.AddRange(mail.References.Reverse()); // newest reference first
            string? replyTo = null;
            if (references.Count > 0 && conversation.Id is { } conversationId)
            {
                var candidates = await db.Communications.IgnoreQueryFilters()
                    .Where(m => m.CompanyId == companyId && m.ConversationId == conversationId && m.InternetMessageId != null && references.Contains(m.InternetMessageId))
                    .Select(m => new { m.Id, m.InternetMessageId }).ToListAsync(cancellationToken);
                replyTo = references.Select(r => candidates.FirstOrDefault(c => c.InternetMessageId == r)?.Id).FirstOrDefault(id => id is not null);
            }

            var html = string.IsNullOrWhiteSpace(mail.HtmlBody) ? null : EmailBodySanitizer.SanitizeHtml(mail.HtmlBody);
            var text = !string.IsNullOrWhiteSpace(mail.TextBody) ? mail.TextBody.Trim() : html is null ? string.Empty : EmailBodySanitizer.ToPlainText(html);
            var subject = mail.Subject.Trim();
            var communication = new Communication
            {
                CompanyId = companyId,
                ContactId = contact.Id,
                Channel = CommunicationChannel.Email,
                Direction = CommunicationDirection.Inbound,
                Subject = subject.Length == 0 ? null : subject,
                Content = subject.Length == 0 ? text : text.Length == 0 ? subject : $"{subject}\n\n{text}",
                HtmlBody = html,
                ProviderMessageId = mail.ProviderMessageId,
                InternetMessageId = mail.InternetMessageId,
                ReplyToCommunicationId = replyTo,
                Status = CommunicationStatus.Received,
                Timestamp = mail.ReceivedAt,
                SenderExternalId = mail.FromEmail,
            };
            db.Communications.Add(communication);

            foreach (var file in mail.Attachments.Where(a => !a.IsInline))
            {
                var type = ChannelMediaRules.Classify(file.MimeType, null);
                communication.Attachments.Add(await media.SaveAsync(companyId, type, file.Content, file.MimeType, file.FileName, null, null, null, null, cancellationToken));
            }

            ConversationWriter.Record(conversation, communication);
            if (await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
            {
                await AnnounceAsync(communication, contact, cancellationToken);
                return true;
            }

            if (attempt >= 2)
            {
                return false; // already stored by a concurrent run
            }
        }
    }

    private async Task AnnounceAsync(Communication communication, Contact contact, CancellationToken cancellationToken)
    {
        await notifier.NotifyNewCommunicationAsync(communication.CompanyId, contact.BranchId, BusinessOS.Application.ViewModels.Communications.CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);
        if (contact.OwnerId is not null)
        {
            var name = $"{contact.FirstName} {contact.LastName}".Trim();
            await notifications.NotifyAsync(communication.CompanyId, contact.OwnerId, NotificationType.NewMessage,
                "New email", $"{name}: {InboundMessagePreview.Truncate(communication.Subject ?? communication.Content)}", "Contact", contact.Id, cancellationToken);
        }

        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", communication.CompanyId, communication.Id, cancellationToken);
        }
    }

}
