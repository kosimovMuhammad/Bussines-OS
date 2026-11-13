using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Gives a usable access token for a connected Gmail / Outlook mailbox. Google and Microsoft access tokens live about
// an hour; the stored refresh token is used to get a new one shortly before expiry (or on demand after the provider
// said 401). Shared by every path that talks to a mailbox - chat sends, EmailService and the inbox sync - so none of
// them sends an expired token. A refresh token the provider refuses (revoked access, or a Google app in "Testing" mode
// whose refresh tokens expire after 7 days) marks the connection "reconnect_required" and surfaces as
// ProviderUnauthorizedException (422 provider_unauthorized).
public interface IEmailAccessTokens
{
    Task<string> GetAsync(OAuthConnection connection, bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public class EmailAccessTokens(IAppDbContext db, IEnumerable<IEmailInboxClient> clients, ITokenCipher tokenCipher) : IEmailAccessTokens
{
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(5);
    public const string ReconnectRequired = "reconnect_required";

    public async Task<string> GetAsync(OAuthConnection connection, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var due = forceRefresh || connection.ExpiresAt is null || connection.ExpiresAt.Value - DateTime.UtcNow < RefreshSkew;
        if (!due)
        {
            return tokenCipher.Decrypt(connection.EncryptedAccessToken);
        }

        var client = clients.FirstOrDefault(c => c.Provider == connection.Provider);
        if (client is null || string.IsNullOrEmpty(connection.EncryptedRefreshToken))
        {
            // Nothing to refresh with: try the stored token; the provider decides.
            return tokenCipher.Decrypt(connection.EncryptedAccessToken);
        }

        OAuthTokenResult refreshed;
        try
        {
            refreshed = await client.RefreshAsync(tokenCipher.Decrypt(connection.EncryptedRefreshToken), cancellationToken);
        }
        catch (ExternalServiceException ex) when (ex.ProviderStatusCode is 401 or 403)
        {
            await MarkAsync(connection, ReconnectRequired, cancellationToken);
            throw new ProviderUnauthorizedException(connection.Provider == Domain.Enums.OAuthProvider.Google ? "Gmail" : "Outlook");
        }

        connection.EncryptedAccessToken = tokenCipher.Encrypt(refreshed.AccessToken);
        connection.ExpiresAt = refreshed.ExpiresAt;
        if (!string.IsNullOrEmpty(refreshed.RefreshToken))
        {
            connection.EncryptedRefreshToken = tokenCipher.Encrypt(refreshed.RefreshToken);
        }

        if (connection.EmailSyncError == ReconnectRequired)
        {
            connection.EmailSyncError = null;
        }

        connection.UpdatedAt = DateTime.UtcNow;
        await SaveAsync(connection, cancellationToken);
        return refreshed.AccessToken;
    }

    // UpdatedAt is left alone on purpose: sends pick the most recently (re)connected mailbox, and a dead one must not
    // jump ahead of a healthy one just because it failed recently.
    private async Task MarkAsync(OAuthConnection connection, string error, CancellationToken cancellationToken)
    {
        connection.EmailSyncError = error;
        await SaveAsync(connection, cancellationToken);
    }

    // The connection may have been loaded untracked (AsNoTracking) by the caller: attach it before saving.
    private async Task SaveAsync(OAuthConnection connection, CancellationToken cancellationToken)
    {
        if (!db.ChangeTracker.Entries<OAuthConnection>().Any(e => ReferenceEquals(e.Entity, connection)))
        {
            db.OAuthConnections.Update(connection);
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
