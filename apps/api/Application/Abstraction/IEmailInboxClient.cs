using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Abstraction;

public record InboundEmailAttachment(string FileName, string MimeType, byte[] Content, bool IsInline);

// A received message, provider-neutral. ProviderMessageId is the provider's own id (Gmail message id / Graph message id)
// and is the dedupe key; InternetMessageId / InReplyTo / References are the RFC 5322 headers used for threading.
public record InboundEmail(
    string ProviderMessageId,
    string? InternetMessageId,
    string? InReplyTo,
    IReadOnlyList<string> References,
    string FromEmail,
    string? FromName,
    string Subject,
    string? TextBody,
    string? HtmlBody,
    DateTime ReceivedAt,
    IReadOnlyList<InboundEmailAttachment> Attachments);

public record EmailSyncPage(IReadOnlyList<InboundEmail> Messages, string NextCursor);

// Reads the mailbox of one connected account (Gmail API / Microsoft Graph). Polling-based on purpose: no public HTTPS
// endpoint, Pub/Sub topic or Graph subscription is needed, which is what makes it work on any deployment (and testable
// with fakes). Cursor semantics are the provider's: Gmail = history id, Outlook = last receivedDateTime.
// Failures are ExternalServiceException with ProviderStatusCode (401 = token revoked -> reconnect).
public interface IEmailInboxClient
{
    OAuthProvider Provider { get; }

    // cursor == null: first sync, reads the last 7 days of the inbox. maxMessages bounds one call so a huge backlog is
    // worked off over several ticks.
    Task<EmailSyncPage> SyncAsync(string accessToken, string? cursor, int maxMessages, CancellationToken cancellationToken = default);

    Task<OAuthTokenResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);
}
