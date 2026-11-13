using System.Net.Mail;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class EmailService(
    IAppDbContext db,
    IGmailClient gmailClient,
    IOutlookClient outlookClient,
    IOAuthStateService oauthState,
    ITokenCipher tokenCipher,
    ILogger<EmailService> logger,
    IUniqueViolationDetector uniqueViolations,
    IChatEventPublisher? events = null,
    IEmailAccessTokens? emailTokens = null) : IEmailService
{
    public string GetGmailAuthUrl(string userId, string companyId) =>
        gmailClient.GetAuthUrl(oauthState.Create(userId, companyId));

    public async Task HandleGmailCallbackAsync(string code, string state, CancellationToken cancellationToken = default)
    {
        var payload = oauthState.Validate(state) ?? throw new UnauthorizedAppException("Invalid or expired state");
        var tokens = await gmailClient.ExchangeCodeAsync(code, cancellationToken);
        await UpsertConnectionAsync(payload.CompanyId, payload.UserId, OAuthProvider.Google, tokens, cancellationToken);
    }

    public string GetOutlookAuthUrl(string userId, string companyId) =>
        outlookClient.GetAuthUrl(oauthState.Create(userId, companyId));

    public async Task HandleOutlookCallbackAsync(string code, string state, CancellationToken cancellationToken = default)
    {
        var payload = oauthState.Validate(state) ?? throw new UnauthorizedAppException("Invalid or expired state");
        var tokens = await outlookClient.ExchangeCodeAsync(code, cancellationToken);
        await UpsertConnectionAsync(payload.CompanyId, payload.UserId, OAuthProvider.Microsoft, tokens, cancellationToken);
    }

    public async Task SendAsync(string companyId, string userId, SendEmailRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        if (string.IsNullOrWhiteSpace(contact.Email))
        {
            throw new BadRequestException("Contact has no email address");
        }

        if (!IsWellFormedEmail(contact.Email))
        {
            throw new BadRequestException("Contact has an invalid email address");
        }

        // Company-scoped, not user-scoped: any user in the company should be able to send
        // through whichever Gmail/Outlook account the company connected, not only their own -
        // matches CompanyService.GetIntegrationsAsync's notion of "connected".
        var connection = await db.OAuthConnections
            .Where(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft))
            .OrderBy(c => c.EmailSyncError == EmailAccessTokens.ReconnectRequired).ThenByDescending(c => c.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No email account connected. Connect Gmail/Outlook in Settings first");

        var channel = connection.Provider == OAuthProvider.Google ? "Gmail" : "Outlook";

        var communication = new Communication
        {
            CompanyId = companyId,
            ContactId = contact.Id,
            Channel = CommunicationChannel.Email,
            Direction = CommunicationDirection.Outbound,
            Content = $"{request.Subject}\n\n{request.Body}",
            Status = CommunicationStatus.Queued,
            SenderUserId = userId,
        };

        // Thread = the contact's address on the connected mailbox. The backfilled ('legacy' account)
        // conversation of this contact is reused. There is no inbound mail sync yet, so no real mail
        // thread ids exist to key on.
        var conversation = await ConversationWriter.EnsureSavedAsync(db, uniqueViolations, () => ConversationWriter.FindOrAddAsync(
            db, companyId, CommunicationChannel.Email, connection.Id, contact.Email.Trim().ToLowerInvariant(), contact.Id, adoptLegacy: true, cancellationToken), cancellationToken);
        ConversationWriter.Record(conversation, communication);

        try
        {
            Task<string?> Send(string accessToken) => connection.Provider == OAuthProvider.Google
                ? gmailClient.SendEmailAsync(accessToken, contact.Email, request.Subject, request.Body, cancellationToken)
                : outlookClient.SendEmailAsync(accessToken, contact.Email, request.Subject, request.Body, cancellationToken);

            string? messageId;
            if (emailTokens is null)
            {
                messageId = await Send(tokenCipher.Decrypt(connection.EncryptedAccessToken));
            }
            else
            {
                // Access tokens live ~1 h: refresh before expiry, and once more if the provider still says 401.
                try
                {
                    messageId = await Send(await emailTokens.GetAsync(connection, cancellationToken: cancellationToken));
                }
                catch (ExternalServiceException ex) when (ex.ProviderStatusCode == 401)
                {
                    messageId = await Send(await emailTokens.GetAsync(connection, forceRefresh: true, cancellationToken));
                }
            }

            communication.Status = CommunicationStatus.Sent;
            communication.ProviderMessageId = messageId;
            logger.LogInformation(
                "{Channel} send succeeded: contactId={ContactId} to={To} sentBy={UserId} messageId={MessageId}",
                channel, contact.Id, MaskEmail(contact.Email), userId, messageId);
        }
        catch (Exception ex)
        {
            communication.Status = CommunicationStatus.Failed;
            db.Communications.Add(communication);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(ex, "{Channel} send failed: contactId={ContactId} to={To} sentBy={UserId}", channel, contact.Id, MaskEmail(contact.Email), userId);
            throw ex switch
            {
                ProviderUnauthorizedException => ex,
                ExternalServiceException ese => ExternalSendErrorMapper.Map(channel, ese),
                _ => new ExternalServiceException($"Failed to send email: {ex.Message}"),
            };
        }

        db.Communications.Add(communication);
        await db.SaveChangesAsync(cancellationToken);
        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", companyId, communication.Id, cancellationToken);
        }
    }

    private static bool IsWellFormedEmail(string email)
    {
        try
        {
            return new MailAddress(email).Address == email;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Same masking intent as WhatsAppService.MaskPhone: keep enough visible for debugging
    // without logging the full address (PII, Information-level logs aren't access-restricted).
    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
        {
            return "***";
        }

        return $"{email[..2]}***{email[at..]}";
    }

    private async Task UpsertConnectionAsync(string companyId, string userId, OAuthProvider provider, OAuthTokenResult tokens, CancellationToken cancellationToken)
    {
        var connection = await db.OAuthConnections
            .SingleOrDefaultAsync(c => c.UserId == userId && c.Provider == provider, cancellationToken);

        if (connection is null)
        {
            connection = new OAuthConnection { CompanyId = companyId, UserId = userId, Provider = provider };
            db.OAuthConnections.Add(connection);
        }

        connection.EncryptedAccessToken = tokenCipher.Encrypt(tokens.AccessToken);
        connection.EncryptedRefreshToken = tokens.RefreshToken is null ? connection.EncryptedRefreshToken : tokenCipher.Encrypt(tokens.RefreshToken);
        connection.ExpiresAt = tokens.ExpiresAt;
        // A (re)connect is a fresh grant: clear "reconnect_required" and make this the mailbox sends use.
        connection.EmailSyncError = null;
        connection.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
    }
}
