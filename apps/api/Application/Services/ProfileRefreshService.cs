using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public interface IProfileRefreshService
{
    // Refreshes up to batchSize conversations whose profile was never fetched or is older than 7 days.
    // Returns how many were refreshed successfully.
    Task<int> RefreshDueAsync(int batchSize, CancellationToken cancellationToken = default);

    // Fetches one conversation's profile now (used right after a brand-new inbound thread, so the real name
    // shows up in seconds instead of on the next periodic tick). Skips threads already fetched or deferred;
    // failures follow the same back-off rules, so the periodic job picks them up later.
    Task<bool> RefreshConversationAsync(string companyId, string conversationId, CancellationToken cancellationToken = default);

    // Fetches the profile again when the last fetch is older than maxAge (used on every inbound message, so a
    // photo or name the customer changed shows up with their next message). Respects a pending back-off.
    Task<bool> RefreshIfStaleAsync(string companyId, string conversationId, TimeSpan maxAge, CancellationToken cancellationToken = default);

    // Fetches the profile right now, whatever the schedule says (the "refresh profile" button).
    Task<bool> RefreshNowAsync(string companyId, string conversationId, CancellationToken cancellationToken = default);
}

// Fetches the other party's public profile (name, username, avatar, verified badge) from the provider and
// stores it on the Conversation; avatars are copied into OUR storage because provider URLs expire.
//
//   Telegram  : name/username come from update.from (kept on TelegramChatLink); avatar = getUserProfilePhotos + getFile.
//   Instagram : User Profile API (name, username, profile_pic, is_verified_user) with the account's own token.
//   WhatsApp  : the Cloud API only gives profile.name in the inbound webhook (set there) - there is no avatar API.
//
// Runs from a hosted service (no request, hence no tenant context): every query ignores the tenant filter and
// carries an explicit CompanyId instead. Failures are classified and retried with back-off (see Defer); one
// conversation failing never aborts the batch. A contact's name is only replaced while NameSource == Auto.
public class ProfileRefreshService(
    IAppDbContext db,
    IInstagramApiClient instagram,
    ITelegramApiClient telegram,
    ITokenCipher tokenCipher,
    IRemoteImageDownloader images,
    IFileStorageService storage,
    ILogger<ProfileRefreshService> logger,
    IChatEventPublisher? events = null) : IProfileRefreshService
{
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(7);
    // A profile without a photo is looked at again much sooner: people often add one after their first message.
    public static readonly TimeSpan RefreshWithoutAvatarAfter = TimeSpan.FromHours(6);
    // An inbound message refreshes a profile fetched longer ago than this.
    public static readonly TimeSpan RefreshOnMessageAfter = TimeSpan.FromHours(1);
    private const long MaxAvatarBytes = 5 * 1024 * 1024;
    private const int MaxFailedAttempts = 8;

    public async Task<int> RefreshDueAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var staleBefore = now - RefreshAfter;
        var noAvatarStaleBefore = now - RefreshWithoutAvatarAfter;

        var due = await db.Conversations.IgnoreQueryFilters()
            .Where(c => (c.Channel == CommunicationChannel.Telegram || c.Channel == CommunicationChannel.Instagram)
                && !c.IsArchived
                && (c.ProfileFetchedAt == null
                    || c.ProfileFetchedAt < staleBefore
                    || (c.AvatarStorageKey == null && c.ProfileFetchedAt < noAvatarStaleBefore))
                && (c.ProfileNextAttemptAt == null || c.ProfileNextAttemptAt <= now))
            .OrderBy(c => c.ProfileFetchedAt ?? DateTime.MinValue)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var refreshed = 0;
        foreach (var conversation in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await RefreshOneAsync(conversation, cancellationToken))
                {
                    refreshed++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Unknown failure: log (no secrets), push the conversation back and carry on with the others.
                logger.LogWarning(ex, "Profile refresh failed unexpectedly for conversation {ConversationId}", conversation.Id);
                Defer(conversation, TimeSpan.FromHours(1), countAttempt: true);
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        return refreshed;
    }

    public async Task<bool> RefreshConversationAsync(string companyId, string conversationId, CancellationToken cancellationToken = default)
    {
        var conversation = await db.Conversations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId
                && (c.Channel == CommunicationChannel.Telegram || c.Channel == CommunicationChannel.Instagram)
                && !c.IsArchived
                && c.ProfileFetchedAt == null
                && c.ProfileNextAttemptAt == null, cancellationToken);
        return conversation is not null && await RefreshGuardedAsync(conversation, cancellationToken);
    }

    public async Task<bool> RefreshIfStaleAsync(string companyId, string conversationId, TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var staleBefore = now - maxAge;
        var conversation = await db.Conversations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId
                && (c.Channel == CommunicationChannel.Telegram || c.Channel == CommunicationChannel.Instagram)
                && (c.ProfileFetchedAt == null || c.ProfileFetchedAt < staleBefore)
                && (c.ProfileNextAttemptAt == null || c.ProfileNextAttemptAt <= now), cancellationToken);
        return conversation is not null && await RefreshGuardedAsync(conversation, cancellationToken);
    }

    public async Task<bool> RefreshNowAsync(string companyId, string conversationId, CancellationToken cancellationToken = default)
    {
        var conversation = await db.Conversations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId
                && (c.Channel == CommunicationChannel.Telegram || c.Channel == CommunicationChannel.Instagram), cancellationToken);
        return conversation is not null && await RefreshGuardedAsync(conversation, cancellationToken);
    }

    private async Task<bool> RefreshGuardedAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        try
        {
            return await RefreshOneAsync(conversation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Immediate profile refresh failed for conversation {ConversationId}", conversation.Id);
            Defer(conversation, TimeSpan.FromHours(1), countAttempt: true);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
    }

    private async Task<bool> RefreshOneAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        try
        {
            var profile = conversation.Channel == CommunicationChannel.Telegram
                ? await FetchTelegramAsync(conversation, cancellationToken)
                : await FetchInstagramAsync(conversation, cancellationToken);

            if (profile is null)
            {
                // Nothing to fetch with (account gone / inactive): look again tomorrow.
                Defer(conversation, TimeSpan.FromDays(1), countAttempt: false);
                await db.SaveChangesAsync(cancellationToken);
                return false;
            }

            await ApplyAsync(conversation, profile, cancellationToken);
            return true;
        }
        catch (ExternalServiceException ex)
        {
            Classify(conversation, ex);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
        catch (RateLimitedException ex)
        {
            Defer(conversation, TimeSpan.FromSeconds(ex.RetryAfterSeconds ?? 900), countAttempt: false);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
    }

    private sealed record FetchedProfile(string? FirstName, string? LastName, string? Username, bool IsVerified, byte[]? Avatar, string? AvatarMime)
    {
        public string? DisplayName => string.Join(' ', new[] { FirstName, LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } n ? n : null;
    }

    private async Task<FetchedProfile?> FetchTelegramAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        var account = await db.TelegramAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.Id == conversation.ChannelAccountId && a.CompanyId == conversation.CompanyId && a.IsActive, cancellationToken);
        if (account is null)
        {
            return null;
        }

        var link = await db.TelegramChatLinks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.CompanyId == conversation.CompanyId && l.ConversationId == conversation.Id, cancellationToken);
        if (link is null)
        {
            return null;
        }

        byte[]? avatar = null;
        string? mime = null;
        if (link.TelegramUserId != 0)
        {
            var botToken = tokenCipher.Decrypt(account.EncryptedBotToken);
            var fileId = await telegram.GetProfilePhotoFileIdAsync(botToken, link.TelegramUserId, cancellationToken);
            if (fileId is not null)
            {
                var file = await telegram.DownloadFileAsync(botToken, fileId, MaxAvatarBytes, cancellationToken);
                if (file is not null && file.MimeType.StartsWith("image/", StringComparison.Ordinal))
                {
                    (avatar, mime) = (file.Content, file.MimeType);
                }
            }
        }

        return new FetchedProfile(link.TelegramFirstName, link.TelegramLastName, link.TelegramUsername, false, avatar, mime);
    }

    private async Task<FetchedProfile?> FetchInstagramAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        var account = await db.InstagramAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.Id == conversation.ChannelAccountId && a.CompanyId == conversation.CompanyId && a.IsActive, cancellationToken);
        if (account is null)
        {
            return null;
        }

        var accessToken = tokenCipher.Decrypt(account.EncryptedAccessToken);
        var profile = await instagram.GetUserProfileAsync(accessToken, conversation.ExternalThreadId, cancellationToken);

        byte[]? avatar = null;
        string? mime = null;
        if (!string.IsNullOrWhiteSpace(profile.ProfilePic))
        {
            var downloaded = await images.DownloadAsync(profile.ProfilePic, MaxAvatarBytes, cancellationToken);
            if (downloaded is { } d)
            {
                (avatar, mime) = (d.Content, d.MimeType);
            }
        }

        return new FetchedProfile(profile.Name, null, profile.Username, profile.IsVerifiedUser == true, avatar, mime);
    }

    private async Task ApplyAsync(Conversation conversation, FetchedProfile profile, CancellationToken cancellationToken)
    {
        conversation.ExternalDisplayName = profile.DisplayName ?? conversation.ExternalDisplayName;
        conversation.ExternalUsername = profile.Username ?? conversation.ExternalUsername;
        conversation.IsVerified = profile.IsVerified;

        string? replacedKey = null;
        if (profile.Avatar is not null && profile.AvatarMime is not null)
        {
            var key = storage.BuildKey(conversation.CompanyId, $"avatars/{conversation.Id}-{Guid.NewGuid().ToString("N")[..8]}.{Extension(profile.AvatarMime)}");
            await storage.UploadAsync(key, profile.Avatar, profile.AvatarMime, cancellationToken);
            replacedKey = conversation.AvatarStorageKey;
            conversation.AvatarStorageKey = key;
        }

        // A name the system chose may follow the provider; a name a person typed never does.
        if (conversation.ContactId is not null)
        {
            var contact = await db.Contacts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == conversation.CompanyId, cancellationToken);
            if (contact is { NameSource: NameSource.Auto })
            {
                var first = !string.IsNullOrWhiteSpace(profile.FirstName) ? profile.FirstName : (string.IsNullOrWhiteSpace(profile.Username) ? null : "@" + profile.Username);
                if (first is not null)
                {
                    contact.FirstName = first;
                    contact.LastName = string.IsNullOrWhiteSpace(profile.LastName) ? null : profile.LastName;
                    contact.UpdatedAt = DateTime.UtcNow;
                }
            }
        }

        conversation.ProfileFetchedAt = DateTime.UtcNow;
        conversation.ProfileFetchAttempts = 0;
        conversation.ProfileNextAttemptAt = null;
        await db.SaveChangesAsync(cancellationToken);

        if (events is not null)
        {
            await events.ProfileUpdatedAsync(conversation.CompanyId, conversation.Id, cancellationToken);
        }

        if (replacedKey is not null)
        {
            try
            {
                await storage.DeleteAsync(replacedKey, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete the replaced avatar of conversation {ConversationId}", conversation.Id);
            }
        }
    }

    // 401/403: the account's token is bad - retry in 6h (the token refresh job / reconnect fixes it).
    // 400/404: the provider refuses this profile (no consent yet, blocked, not found) - not worth retrying
    //          before the normal weekly refresh.
    // 429: honour Retry-After. Anything else (timeout, 5xx): exponential back-off, then give up until next week.
    private void Classify(Conversation conversation, ExternalServiceException ex)
    {
        logger.LogInformation("Profile fetch for conversation {ConversationId} failed: status={Status} timeout={Timeout}",
            conversation.Id, ex.ProviderStatusCode, ex.IsTimeout);

        switch (ex.ProviderStatusCode)
        {
            case 401 or 403:
                Defer(conversation, TimeSpan.FromHours(6), countAttempt: false);
                break;
            case 400 or 404:
                conversation.ProfileFetchedAt = DateTime.UtcNow;
                conversation.ProfileFetchAttempts = 0;
                conversation.ProfileNextAttemptAt = null;
                break;
            case 429:
                Defer(conversation, TimeSpan.FromSeconds(ex.RetryAfterSeconds ?? 900), countAttempt: false);
                break;
            default:
                Defer(conversation, Backoff(conversation.ProfileFetchAttempts), countAttempt: true);
                break;
        }
    }

    public static TimeSpan Backoff(int attempts) => TimeSpan.FromMinutes(Math.Min(5 * Math.Pow(2, attempts), 360));

    private static void Defer(Conversation conversation, TimeSpan by, bool countAttempt)
    {
        if (countAttempt)
        {
            conversation.ProfileFetchAttempts++;
            if (conversation.ProfileFetchAttempts >= MaxFailedAttempts)
            {
                // Give up until the normal weekly refresh.
                conversation.ProfileFetchedAt = DateTime.UtcNow;
                conversation.ProfileFetchAttempts = 0;
                conversation.ProfileNextAttemptAt = null;
                return;
            }
        }

        conversation.ProfileNextAttemptAt = DateTime.UtcNow + by;
    }

    private static string Extension(string mime) => mime.ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => "jpg",
    };
}
