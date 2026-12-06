using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Billing;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Tests.TestSupport;

public class NoopBackgroundTaskQueue : IBackgroundTaskQueue
{
    public ValueTask QueueAsync(Func<IServiceProvider, CancellationToken, ValueTask> workItem) => ValueTask.CompletedTask;

    public ValueTask<Func<IServiceProvider, CancellationToken, ValueTask>> DequeueAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not needed in unit tests");
}

public class FakePasswordHasher : IPasswordHasher
{
    public Task<string> HashAsync(string password) => Task.FromResult($"hashed:{password}");

    public Task<bool> VerifyAsync(string hash, string password) => Task.FromResult(hash == $"hashed:{password}");
}

public class FakeCompanyDataPurger : ICompanyDataPurger
{
    public List<string> Purged { get; } = [];

    public Task PurgeAsync(string companyId, CancellationToken cancellationToken = default)
    {
        Purged.Add(companyId);
        return Task.CompletedTask;
    }
}

public class FakeFileStorageService : IFileStorageService
{
    public string BuildKey(string companyId, string filename) => $"{companyId}/{filename}";

    public string GetPresignedUploadUrl(string key, string mimeType) => $"https://fake-storage.test/upload/{key}";

    public string GetPresignedDownloadUrl(string key) => $"https://fake-storage.test/download/{key}";

    public List<string> Uploaded { get; } = [];
    public List<string> Deleted { get; } = [];

    public Dictionary<string, byte[]> Content { get; } = [];

    public Task UploadAsync(string key, byte[] content, string mimeType, CancellationToken cancellationToken = default)
    {
        Uploaded.Add(key);
        Content[key] = content;
        return Task.CompletedTask;
    }

    public Task<byte[]?> DownloadAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(Content.TryGetValue(key, out var bytes) ? bytes : null);

    public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(Content.TryGetValue(key, out var bytes) ? (long?)bytes.Length : null);

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        Deleted.Add(key);
        return Task.CompletedTask;
    }
}

public class FakeTokenService : ITokenService
{
    public string CreateAccessToken(string userId, string companyId, Role role, string? branchId = null) => $"access:{userId}";

    public (string Token, string Jti) CreateRefreshToken(string userId) => ($"refresh:{userId}", Guid.NewGuid().ToString());

    public RefreshTokenPayload? ValidateRefreshToken(string token) => null;

    public RefreshTokenPayload? DecodeRefreshTokenUnsafe(string token) => null;
}

public class FakeEmailService : IEmailService
{
    public List<SendEmailRequest> SentEmails { get; } = [];

    public string GetGmailAuthUrl(string userId, string companyId) => string.Empty;

    public Task HandleGmailCallbackAsync(string code, string state, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public string GetOutlookAuthUrl(string userId, string companyId) => string.Empty;

    public Task HandleOutlookCallbackAsync(string code, string state, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SendAsync(string companyId, string userId, SendEmailRequest request, CancellationToken cancellationToken = default)
    {
        SentEmails.Add(request);
        return Task.CompletedTask;
    }
}

public class FakeWhatsAppService : IWhatsAppService
{
    public List<SendWhatsAppRequest> SentMessages { get; } = [];

    public Task<IReadOnlyList<WhatsAppAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WhatsAppAccountDto>>([]);

    public Task RemoveAccountAsync(string companyId, string actorUserId, string id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task SendAsync(string companyId, SendWhatsAppRequest request, CancellationToken cancellationToken = default)
    {
        SentMessages.Add(request);
        return Task.CompletedTask;
    }

    public Task ProcessIncomingMessageAsync(IncomingWhatsAppMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ProcessIncomingReactionAsync(IncomingWhatsAppReaction reaction, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<WhatsAppSendResult> SendPlatformTextMessageAsync(string actorUserId, SendPlatformWhatsAppTextRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<WhatsAppSendResult> SendPlatformTemplateMessageAsync(string actorUserId, SendPlatformWhatsAppTemplateRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");
}

public class NoopWorkflowRateLimiter : IWorkflowRateLimiter
{
    public bool TryAcquire(string companyId) => true;
}

public class NoopLimitEnforcementService : ILimitEnforcementService
{
    public Task CheckLimitAsync(string companyId, string metricKey, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<UsageMetricDto>> GetUsageAsync(string companyId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<UsageMetricDto>>([]);

    public Task<IReadOnlyList<string>> FindLimitViolationsAsync(string companyId, string targetPlanId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

public class NoopFeatureAccessService : IFeatureAccessService
{
    public Task<bool> HasFeatureAsync(string companyId, string featureKey, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<IReadOnlyDictionary<string, bool>> GetFeatureFlagsAsync(string companyId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, bool>>(new Dictionary<string, bool>());
}

public class FakePaymentProvider : IPaymentProvider
{
    public string ProviderName => "fake";
    public bool NextChargeSucceeds { get; set; } = true;
    public string NextProviderTransactionId { get; set; } = "txn-1";
    public WebhookEvent? NextWebhookEvent { get; set; }

    public Task<ChargeResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextChargeSucceeds
            ? new ChargeResult(true, NextProviderTransactionId, null)
            : new ChargeResult(false, null, "Declined"));

    public Task<WebhookEvent> ParseWebhookAsync(string rawPayload, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextWebhookEvent ?? new WebhookEvent(false, null, PaymentTransactionStatus.Pending));
}

public class FakeOAuthStateService : IOAuthStateService
{
    public string Create(string userId, string companyId, string? locale = null) => $"{userId}:{companyId}";

    public OAuthStatePayload? Validate(string state) => null;
}

public class FakeTokenCipher : ITokenCipher
{
    public string Encrypt(string plaintext) => $"enc:{plaintext}";

    public string Decrypt(string ciphertext) => ciphertext.StartsWith("enc:", StringComparison.Ordinal) ? ciphertext[4..] : ciphertext;
}

public class FakeRealtimeNotifier : IRealtimeNotifier
{
    public List<CommunicationDto> Notified { get; } = [];
    public List<CommunicationDto> NotifiedCompanyLevel { get; } = [];
    public List<ChatEvent> Events { get; } = [];
    public List<(string CompanyId, string UserId, string Name, object Payload)> UserEvents { get; } = [];
    public List<(string CompanyId, string UserId, string Name, object Payload, string? Exclude)> UserEventsEx { get; } = [];
    public List<(string ConnectionId, string Name, object Payload)> ConnectionEvents { get; } = [];

    public Task PublishToConnectionAsync(string connectionId, string eventName, object payload, CancellationToken cancellationToken = default)
    {
        ConnectionEvents.Add((connectionId, eventName, payload));
        return Task.CompletedTask;
    }
    public List<(string CompanyId, string ConversationId, string Name, object Payload, string? Exclude)> ConversationEvents { get; } = [];

    public Task PublishToUserAsync(string companyId, string userId, string eventName, object payload, CancellationToken cancellationToken = default, string? excludeConnectionId = null)
    {
        UserEvents.Add((companyId, userId, eventName, payload));
        UserEventsEx.Add((companyId, userId, eventName, payload, excludeConnectionId));
        return Task.CompletedTask;
    }

    public Task PublishToConversationAsync(string companyId, string conversationId, string eventName, object payload, string? excludeConnectionId = null, CancellationToken cancellationToken = default)
    {
        ConversationEvents.Add((companyId, conversationId, eventName, payload, excludeConnectionId));
        return Task.CompletedTask;
    }

    public Task PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken = default)
    {
        Events.Add(chatEvent);
        return Task.CompletedTask;
    }

    public Task NotifyNewCommunicationAsync(string companyId, string? branchId, CommunicationDto communication, CancellationToken cancellationToken = default)
    {
        Notified.Add(communication);
        return Task.CompletedTask;
    }

    public Task NotifyCompanyLevelCommunicationAsync(string companyId, CommunicationDto communication, CancellationToken cancellationToken = default)
    {
        NotifiedCompanyLevel.Add(communication);
        return Task.CompletedTask;
    }
}

// Every send call throws NextSendException if set, otherwise returns NextMessageId - lets a
// test simulate a specific provider failure (auth/rate-limit/timeout/rejection) by setting
// NextSendException to the exact exception the real client would throw for that case.
public class FakeWhatsAppClient : IWhatsAppClient
{
    public List<(string To, string Type, string Mime, string FileName, string? Caption, bool Voice, int Bytes)> SentMedia { get; } = [];
    public (byte[] Content, string MimeType)? NextDownload { get; set; }

    // When true every send returns a distinct id (NextMessageId + counter), like a real provider.
    public bool UniqueIds { get; set; }
    private int idCounter;
    private string? NextId() => UniqueIds ? $"{NextMessageId}.{++idCounter}" : NextMessageId;

    public List<(string To, string Message, string ReplyTo)> SentReplies { get; } = [];
    public List<(string To, string MessageId, string? Emoji)> SentReactions { get; } = [];
    public List<(string To, string Template, string Language)> SentTenantTemplates { get; } = [];

    public Exception? NextSendException { get; set; }
    public string? NextMessageId { get; set; } = "wamid.fake";
    public List<(string To, string Message)> SentTenantMessages { get; } = [];
    public List<(string To, string Message)> SentPlatformTextMessages { get; } = [];
    public List<(string To, string TemplateName, string LanguageCode)> SentPlatformTemplateMessages { get; } = [];

    // ---- Scriptable onboarding surface (Embedded Signup tests) ----
    public string NextExchangedToken { get; set; } = "business-token";
    public Exception? NextExchangeException { get; set; }
    public List<string> ExchangedCodes { get; } = [];

    public Task<WhatsAppOAuthTokenResult> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ExchangedCodes.Add(code);
        return NextExchangeException is not null
            ? throw NextExchangeException
            : Task.FromResult(new WhatsAppOAuthTokenResult(NextExchangedToken, null));
    }

    public Task<WhatsAppOAuthTokenResult> ExchangeForLongLivedTokenAsync(string token, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Embedded Signup must not run fb_exchange_token");

    public Exception? NextSubscribeException { get; set; }
    public List<string> SubscribedWabaIds { get; } = [];

    public Task SubscribeWebhookAsync(string accessToken, string wabaId, CancellationToken cancellationToken = default)
    {
        SubscribedWabaIds.Add(wabaId);
        return NextSubscribeException is not null ? throw NextSubscribeException : Task.CompletedTask;
    }

    public List<string> UnsubscribedWabaIds { get; } = [];
    public Exception? NextUnsubscribeException { get; set; }

    public Task UnsubscribeWebhookAsync(string accessToken, string wabaId, CancellationToken cancellationToken = default)
    {
        UnsubscribedWabaIds.Add(wabaId);
        return NextUnsubscribeException is not null ? throw NextUnsubscribeException : Task.CompletedTask;
    }

    public WhatsAppTokenInfo? NextTokenInfo { get; set; }
    public Exception? NextDebugTokenException { get; set; }

    public Task<WhatsAppTokenInfo> DebugTokenAsync(string inputToken, CancellationToken cancellationToken = default) =>
        NextDebugTokenException is not null
            ? throw NextDebugTokenException
            : Task.FromResult(NextTokenInfo ?? throw new NotSupportedException("Set NextTokenInfo"));

    // WABA id -> numbers that WABA lists
    public Dictionary<string, List<WhatsAppPhoneNumberInfo>> PhoneNumbersByWaba { get; } = [];
    public Dictionary<string, WhatsAppPhoneNumberInfo> PhoneNumberDetails { get; } = [];
    public Exception? NextPhoneNumberDetailsException { get; set; }

    public Task<IReadOnlyList<WhatsAppPhoneNumberInfo>> GetWabaPhoneNumbersAsync(string accessToken, string wabaId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WhatsAppPhoneNumberInfo>>(PhoneNumbersByWaba.TryGetValue(wabaId, out var list) ? list : []);

    public Task<WhatsAppPhoneNumberInfo> GetPhoneNumberAsync(string accessToken, string phoneNumberId, CancellationToken cancellationToken = default)
    {
        if (NextPhoneNumberDetailsException is not null)
        {
            throw NextPhoneNumberDetailsException;
        }

        return Task.FromResult(PhoneNumberDetails.TryGetValue(phoneNumberId, out var info)
            ? info
            : PhoneNumbersByWaba.Values.SelectMany(v => v).First(n => n.Id == phoneNumberId));
    }

    public Exception? NextRegisterException { get; set; }
    public List<(string PhoneNumberId, string Pin)> Registered { get; } = [];

    public Task RegisterPhoneNumberAsync(string accessToken, string phoneNumberId, string pin, CancellationToken cancellationToken = default)
    {
        Registered.Add((phoneNumberId, pin));
        return NextRegisterException is not null ? throw NextRegisterException : Task.CompletedTask;
    }

    public Task<string?> RequestSmbAppDataSyncAsync(string accessToken, string phoneNumberId, string syncType, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("History/contact sync is requested in a later phase");

    public Task<string?> GetVerifiedNameAsync(string accessToken, string phoneNumberId, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> SendMediaMessageAsync(string phoneNumberId, string accessToken, string to, string type, byte[] content, string mimeType, string fileName, string? caption, bool isVoice, string? replyToMessageId, CancellationToken cancellationToken = default)
    {
        SentMedia.Add((to, type, mimeType, fileName, caption, isVoice, content.Length));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<(byte[] Content, string MimeType)?> DownloadMediaAsync(string accessToken, string mediaId, long maxBytes, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextDownload);

    public Task<string?> SendTextReplyAsync(string phoneNumberId, string accessToken, string to, string message, string replyToMessageId, CancellationToken cancellationToken = default)
    {
        SentReplies.Add((to, message, replyToMessageId));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<string?> SendReactionAsync(string phoneNumberId, string accessToken, string to, string messageId, string? emoji, CancellationToken cancellationToken = default)
    {
        SentReactions.Add((to, messageId, emoji));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public List<WhatsAppTemplateInfo> Templates { get; } = [];
    public int TemplateListCalls { get; private set; }
    public List<IReadOnlyList<WhatsAppTemplateComponent>?> SentTemplateComponents { get; } = [];

    public Task<IReadOnlyList<WhatsAppTemplateInfo>> GetMessageTemplatesAsync(string accessToken, string wabaId, CancellationToken cancellationToken = default)
    {
        TemplateListCalls++;
        return Task.FromResult<IReadOnlyList<WhatsAppTemplateInfo>>(Templates.ToList());
    }

    public Task<string?> SendTemplateMessageAsync(string phoneNumberId, string accessToken, string to, string templateName, string languageCode, IReadOnlyList<WhatsAppTemplateComponent>? components = null, CancellationToken cancellationToken = default)
    {
        SentTemplateComponents.Add(components);
        SentTenantTemplates.Add((to, templateName, languageCode));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<string?> SendTextMessageAsync(string phoneNumberId, string accessToken, string to, string message, CancellationToken cancellationToken = default)
    {
        SentTenantMessages.Add((to, message));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<string?> SendPlatformTextMessageAsync(string to, string message, CancellationToken cancellationToken = default)
    {
        SentPlatformTextMessages.Add((to, message));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<string?> SendPlatformTemplateMessageAsync(string to, string templateName, string languageCode, CancellationToken cancellationToken = default)
    {
        SentPlatformTemplateMessages.Add((to, templateName, languageCode));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }
}

public class FakeTelegramApiClient : ITelegramApiClient
{
    public bool UniqueIds { get; set; }
    private long idCounter;
    private long? NextId() => UniqueIds && NextMessageId is { } id ? id + ++idCounter : NextMessageId;

    public List<string> Calls { get; } = [];
    public Exception? NextActionException { get; set; }

    public string? NextProfilePhotoFileId { get; set; }
    public TelegramDownloadedFile? NextDownload { get; set; }
    public Exception? NextProfileException { get; set; }
    public int ProfilePhotoCalls { get; private set; }

    public Exception? NextSendException { get; set; }
    public long? NextMessageId { get; set; } = 555;
    public List<(long ChatId, string Text)> SentMessages { get; } = [];

    public Task<TelegramUser> GetMeAsync(string botToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<long?> SendMessageAsync(string botToken, long chatId, string text, CancellationToken cancellationToken = default)
    {
        SentMessages.Add((chatId, text));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task SendMessageWithContactRequestAsync(string botToken, long chatId, string text, string buttonText, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SetWebhookAsync(string botToken, string webhookUrl, string secretToken, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<long?> SendMessageAsync(string botToken, long chatId, string text, long? replyToMessageId, IReadOnlyList<IReadOnlyList<TelegramButton>>? buttons, CancellationToken cancellationToken = default)
    {
        Calls.Add($"send:{chatId}:{text}:reply={replyToMessageId}:buttons={buttons?.Sum(r => r.Count) ?? 0}");
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task EditMessageTextAsync(string botToken, long chatId, long messageId, string text, bool isCaption, CancellationToken cancellationToken = default) => Act($"edit:{chatId}:{messageId}:{text}:caption={isCaption}");

    public Task DeleteMessageAsync(string botToken, long chatId, long messageId, CancellationToken cancellationToken = default) => Act($"delete:{chatId}:{messageId}");

    public Task SetReactionAsync(string botToken, long chatId, long messageId, string? emoji, CancellationToken cancellationToken = default) => Act($"react:{chatId}:{messageId}:{emoji}");

    public Task PinMessageAsync(string botToken, long chatId, long messageId, bool pin, CancellationToken cancellationToken = default) => Act($"pin:{chatId}:{messageId}:{pin}");

    public List<(TelegramMediaKind Kind, string Mime, string FileName, string? Caption, int Bytes)> SentMedia { get; } = [];

    public Task<long?> SendMediaAsync(string botToken, long chatId, TelegramMediaKind kind, byte[] content, string fileName, string mimeType, string? caption, long? replyToMessageId, int? durationSec, CancellationToken cancellationToken = default)
    {
        SentMedia.Add((kind, mimeType, fileName, caption, content.Length));
        Calls.Add($"media:{chatId}:{kind}:reply={replyToMessageId}:dur={durationSec}");
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task AnswerCallbackQueryAsync(string botToken, string callbackQueryId, CancellationToken cancellationToken = default) => Act($"answer:{callbackQueryId}");

    private Task Act(string call)
    {
        Calls.Add(call);
        return NextActionException is not null ? throw NextActionException : Task.CompletedTask;
    }

    public Task<string?> GetProfilePhotoFileIdAsync(string botToken, long userId, CancellationToken cancellationToken = default)
    {
        ProfilePhotoCalls++;
        return NextProfileException is not null ? throw NextProfileException : Task.FromResult(NextProfilePhotoFileId);
    }

    public Task<TelegramDownloadedFile?> DownloadFileAsync(string botToken, string fileId, long maxBytes, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextDownload);
}

public class FakeInstagramApiClient : IInstagramApiClient
{
    public bool UniqueIds { get; set; }
    private int idCounter;
    private string? NextId() => UniqueIds ? $"{NextMessageId}.{++idCounter}" : NextMessageId;

    public List<string> Calls { get; } = [];
    public Exception? NextActionException { get; set; }

    public InstagramUserProfile NextProfile { get; set; } = new(null, null, null, null);
    public Exception? NextProfileException { get; set; }
    public int ProfileCalls { get; private set; }

    public Exception? NextSendException { get; set; }
    public string? NextMessageId { get; set; } = "mid.fake";
    public List<(string RecipientIgsid, string Text)> SentMessages { get; } = [];
    public InstagramUserInfo? NextAccountInfo { get; set; }
    public List<string> SubscribedAccountIds { get; } = [];

    public string GetAuthUrl(string state) => throw new NotSupportedException("Not needed in unit tests");

    public Task<InstagramOAuthTokenResult> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<InstagramOAuthTokenResult> ExchangeForLongLivedTokenAsync(string shortLivedToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<InstagramOAuthTokenResult> RefreshLongLivedTokenAsync(string longLivedToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<InstagramUserInfo> GetAccountInfoAsync(string accessToken, CancellationToken cancellationToken = default) =>
        NextAccountInfo is { } info ? Task.FromResult(info) : throw new NotSupportedException("Not needed in unit tests");

    public Task<string?> SendMessageAsync(string accessToken, string igUserId, string recipientIgsid, string text, CancellationToken cancellationToken = default)
    {
        SentMessages.Add((recipientIgsid, text));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task SubscribeWebhookAsync(string accessToken, string igUserId, CancellationToken cancellationToken = default)
    {
        SubscribedAccountIds.Add(igUserId);
        return Task.CompletedTask;
    }

    public Task<string?> SendAttachmentAsync(string accessToken, string igUserId, string recipientIgsid, string type, string url, string? replyToMid, CancellationToken cancellationToken = default)
    {
        Calls.Add($"attach:{recipientIgsid}:{type}:{url}");
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task<string?> SendReplyAsync(string accessToken, string igUserId, string recipientIgsid, string text, string replyToMid, CancellationToken cancellationToken = default)
    {
        Calls.Add($"reply:{recipientIgsid}:{text}:{replyToMid}");
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextId());
    }

    public Task ReactAsync(string accessToken, string igUserId, string recipientIgsid, string messageId, string? emoji, CancellationToken cancellationToken = default)
    {
        Calls.Add($"react:{recipientIgsid}:{messageId}:{emoji}");
        return NextActionException is not null ? throw NextActionException : Task.CompletedTask;
    }

    public Task<InstagramUserProfile> GetUserProfileAsync(string accessToken, string instagramScopedId, CancellationToken cancellationToken = default)
    {
        ProfileCalls++;
        return NextProfileException is not null ? throw NextProfileException : Task.FromResult(NextProfile);
    }
}

public class FakeGmailClient : IGmailClient
{
    public Exception? NextSendException { get; set; }
    public string? NextMessageId { get; set; } = "gmail-msg-fake";
    public List<(string To, string Subject, string Body)> SentEmails { get; } = [];

    public string GetAuthUrl(string state) => string.Empty;

    public Task<OAuthTokenResult> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<string?> SendEmailAsync(string accessToken, string toEmail, string subject, string body, CancellationToken cancellationToken = default)
    {
        SentEmails.Add((toEmail, subject, body));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextMessageId);
    }
}

public class FakeOutlookClient : IOutlookClient
{
    public Exception? NextSendException { get; set; }
    public string? NextMessageId { get; set; }
    public List<(string To, string Subject, string Body)> SentEmails { get; } = [];

    public string GetAuthUrl(string state) => string.Empty;

    public Task<OAuthTokenResult> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not needed in unit tests");

    public Task<string?> SendEmailAsync(string accessToken, string toEmail, string subject, string body, CancellationToken cancellationToken = default)
    {
        SentEmails.Add((toEmail, subject, body));
        return NextSendException is not null ? throw NextSendException : Task.FromResult(NextMessageId);
    }
}

// Round-trips the state so tests can mint and validate it; Validate returns null for anything it
// did not create (tampered / foreign state).
public class RoundTripOAuthStateService : IOAuthStateService
{
    public string Create(string userId, string companyId, string? locale = null) => $"state|{userId}|{companyId}|{locale}";

    public OAuthStatePayload? Validate(string state)
    {
        var parts = state.Split('|');
        return parts.Length == 4 && parts[0] == "state" ? new OAuthStatePayload(parts[1], parts[2], string.IsNullOrEmpty(parts[3]) ? null : parts[3]) : null;
    }
}

public class FakeRemoteImageDownloader : IRemoteImageDownloader
{
    public (byte[] Content, string MimeType)? Next { get; set; } = (new byte[] { 1, 2, 3 }, "image/jpeg");
    public List<string> Urls { get; } = [];

    public Task<(byte[] Content, string MimeType)?> DownloadAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
    {
        Urls.Add(url);
        return Task.FromResult(Next);
    }

    public Task<(byte[] Content, string MimeType)?> DownloadFileAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
    {
        Urls.Add(url);
        return Task.FromResult(Next);
    }
}

public class FakeAudioTranscoder : IAudioTranscoder
{
    public bool IsAvailable { get; set; } = true;
    public int Converted { get; private set; }

    public Task<byte[]?> ToOggOpusAsync(byte[] input, CancellationToken cancellationToken = default)
    {
        Converted++;
        return Task.FromResult<byte[]?>(IsAvailable ? [0x4f, 0x67, 0x67, 0x53] : null);
    }

    public int ConvertedToM4a { get; private set; }

    public Task<byte[]?> ToM4aAsync(byte[] input, CancellationToken cancellationToken = default)
    {
        ConvertedToM4a++;
        return Task.FromResult<byte[]?>(IsAvailable ? [0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x4D, 0x34, 0x41, 0x20] : null);
    }

    public Task<AudioInfo?> AnalyzeAsync(byte[] input, CancellationToken cancellationToken = default) =>
        Task.FromResult<AudioInfo?>(IsAvailable ? new AudioInfo(7, Convert.ToBase64String(new byte[64])) : null);
}
