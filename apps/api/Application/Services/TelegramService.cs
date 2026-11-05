using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class TelegramService(
    IAppDbContext db,
    ITelegramApiClient client,
    ITokenCipher tokenCipher,
    IConfiguration configuration,
    IRealtimeNotifier notifier,
    INotificationService notifications,
    ILogger<TelegramService> logger,
    IUniqueViolationDetector uniqueViolations,
    IChatEventPublisher? events = null,
    IInboundMediaStore? media = null) : ITelegramService
{
    private const string WelcomeMessage = "Салом! Барои робита бо мо, лутфан рақами телефони худро мубодила кунед.";
    private const string ContactButtonText = "Ба мо рақами худро фиристед";

    public async Task<IReadOnlyList<TelegramAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var accounts = await db.TelegramAccounts.Where(a => a.CompanyId == companyId).ToListAsync(cancellationToken);
        return accounts.Select(ToDto).ToList();
    }

    public async Task<TelegramAccountDto> ConnectAccountAsync(string companyId, ConnectTelegramAccountRequest request, CancellationToken cancellationToken = default)
    {
        // Verifies the token is real before we ever persist it - GetMeAsync throws
        // ExternalServiceException (via TelegramApiClient) if Telegram rejects it.
        var botInfo = await client.GetMeAsync(request.BotToken, cancellationToken);
        var botUsername = botInfo.Username;
        if (string.IsNullOrWhiteSpace(botUsername))
        {
            throw new ExternalServiceException("This Telegram bot has no username configured");
        }

        var account = await db.TelegramAccounts
            .SingleOrDefaultAsync(a => a.CompanyId == companyId && a.BotUsername == botUsername, cancellationToken);

        if (account is null)
        {
            account = new TelegramAccount { CompanyId = companyId, BotUsername = botUsername };
            db.TelegramAccounts.Add(account);
        }

        account.EncryptedBotToken = tokenCipher.Encrypt(request.BotToken);
        account.IsActive = true;
        account.UpdatedAt = DateTime.UtcNow;

        var publicUrl = configuration["PUBLIC_URL"]
            ?? throw new InvalidOperationException("PUBLIC_URL is not configured (set it via user secrets or an environment variable)");
        var webhookUrl = $"{publicUrl.TrimEnd('/')}/webhooks/telegram/{account.WebhookSecret}";
        // SetWebhookAsync throws ExternalServiceException (mapped to a 502 by
        // ExceptionHandlingMiddleware) if Telegram rejects the registration, so a failure here
        // surfaces to the caller instead of silently leaving the bot without a working webhook.
        await client.SetWebhookAsync(request.BotToken, webhookUrl, account.WebhookSecret, cancellationToken);
        logger.LogInformation("Telegram webhook registered for bot {BotUsername} at {WebhookUrl}", botUsername, webhookUrl);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is System.Data.Common.DbException { SqlState: "23505" })
        {
            // botUsername is unique across all companies - a Telegram bot username can only
            // ever belong to one bot, so this is a real conflict, not a bug.
            throw new ConflictException("This Telegram bot is already connected to another account.");
        }

        return ToDto(account);
    }

    public async Task SendAsync(string companyId, SendTelegramMessageRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        // A contact can have a chat with each of the company's bots; reply through the most recent one whose
        // bot is still connected (a chat can only be answered by the bot it started with).
        var links = await db.TelegramChatLinks.Where(l => l.CompanyId == companyId && l.ContactId == contact.Id)
            .OrderByDescending(l => l.LinkedAt).ThenByDescending(l => l.CreatedAt).ToListAsync(cancellationToken);
        if (links.Count == 0)
        {
            throw new BadRequestException("This contact has not started a conversation with the Telegram bot yet");
        }

        var activeBots = await db.TelegramAccounts.Where(a => a.CompanyId == companyId && a.IsActive).OrderByDescending(a => a.CreatedAt).ToListAsync(cancellationToken);
        if (activeBots.Count == 0)
        {
            throw new BadRequestException("No Telegram bot connected. Connect a Telegram bot in Settings first");
        }

        var link = links.FirstOrDefault(l => activeBots.Any(b => b.Id == l.TelegramAccountId)) ?? links[0];
        var account = activeBots.FirstOrDefault(b => b.Id == link.TelegramAccountId) ?? activeBots[0];

        var botToken = tokenCipher.Decrypt(account.EncryptedBotToken);

        var communication = new Communication
        {
            CompanyId = companyId,
            ContactId = contact.Id,
            Channel = CommunicationChannel.Telegram,
            Direction = CommunicationDirection.Outbound,
            Content = request.Message,
            Status = CommunicationStatus.Queued,
        };

        // Message + conversation + LastMessage* are saved by the single SaveChanges below.
        var conversation = await ConversationWriter.EnsureSavedAsync(db, uniqueViolations, () => ConversationWriter.ResolveForLinkAsync(
            db, companyId, link.ConversationId, CommunicationChannel.Telegram, account.Id, link.ChatId.ToString(), contact.Id, cancellationToken), cancellationToken);
        link.ConversationId = conversation.Id;
        ConversationWriter.Record(conversation, communication);

        try
        {
            var messageId = await client.SendMessageAsync(botToken, link.ChatId, request.Message, cancellationToken);
            communication.Status = CommunicationStatus.Sent;
            communication.ProviderMessageId = messageId?.ToString();
            logger.LogInformation(
                "Telegram send succeeded: contactId={ContactId} chatId={ChatId} messageId={MessageId}",
                contact.Id, link.ChatId, messageId);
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
            logger.LogInformation(ex, "Telegram send failed: contactId={ContactId} chatId={ChatId}", contact.Id, link.ChatId);
            throw ex is ExternalServiceException ese
                ? ExternalSendErrorMapper.Map("Telegram", ese)
                : new ExternalServiceException($"Failed to send Telegram message: {ex.Message}");
        }

        db.Communications.Add(communication);
        await db.SaveChangesAsync(cancellationToken);
        await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);
        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", companyId, communication.Id, cancellationToken);
        }
    }

    public Task ProcessWebhookAsync(string webhookSecret, string rawJson, CancellationToken cancellationToken = default) =>
        InboundPersistence.RunAsync(() => ProcessWebhookOnceAsync(webhookSecret, rawJson, cancellationToken), logger, "Telegram webhook");

    // One attempt. Returns false only when the save hit a unique violation (duplicate/concurrent
    // delivery) - RunAsync then re-runs it against fresh state, where the AnyAsync fast path skips.
    private async Task<bool> ProcessWebhookOnceAsync(string webhookSecret, string rawJson, CancellationToken cancellationToken)
    {
        var account = await db.TelegramAccounts.SingleOrDefaultAsync(a => a.WebhookSecret == webhookSecret && a.IsActive, cancellationToken);
        if (account is null)
        {
            logger.LogWarning("Telegram webhook: received update for unknown or inactive account");
            return true;
        }

        TelegramUpdate? update;
        try
        {
            update = JsonSerializer.Deserialize<TelegramUpdate>(rawJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Telegram webhook: failed to deserialize update for company {CompanyId}", account.CompanyId);
            return true;
        }

        if (update?.EditedMessage is { } edited)
        {
            return await HandleEditedAsync(account, edited, cancellationToken);
        }

        if (update?.MessageReaction is { } reaction)
        {
            return await HandleReactionAsync(account, reaction, cancellationToken);
        }

        if (update?.CallbackQuery is { } callback)
        {
            return await HandleCallbackAsync(account, callback, cancellationToken);
        }

        var message = update?.Message;
        if (message is null)
        {
            logger.LogInformation("Telegram webhook: received update {UpdateId} with no message; skipping", update?.UpdateId);
            return true;
        }

        logger.LogInformation(
            "Telegram webhook: received message {MessageId} from chat {ChatId}", message.MessageId, message.Chat.Id);

        // Local first: the retry after a unique violation starts from a cleared change tracker, but an
        // earlier step of this same attempt may already have added the link.
        var link = db.TelegramChatLinks.Local.FirstOrDefault(l => l.CompanyId == account.CompanyId && l.TelegramAccountId == account.Id && l.ChatId == message.Chat.Id)
            ?? await db.TelegramChatLinks.SingleOrDefaultAsync(
                l => l.CompanyId == account.CompanyId && l.TelegramAccountId == account.Id && l.ChatId == message.Chat.Id, cancellationToken);

        // A link that predates per-bot links and could not be attributed to a bot ("legacy") is adopted by the
        // first bot that receives the chat.
        link ??= await db.TelegramChatLinks.FirstOrDefaultAsync(
            l => l.CompanyId == account.CompanyId && l.TelegramAccountId == "legacy" && l.ChatId == message.Chat.Id, cancellationToken);
        if (link is not null)
        {
            link.TelegramAccountId = account.Id;
        }

        if (link is null)
        {
            link = new TelegramChatLink
            {
                CompanyId = account.CompanyId,
                TelegramAccountId = account.Id,
                ChatId = message.Chat.Id,
                TelegramUserId = message.From?.Id ?? 0,
            };
            db.TelegramChatLinks.Add(link);
        }

        // Refresh identity fields every message - Telegram usernames/names can change.
        link.TelegramUsername = message.From?.Username ?? link.TelegramUsername;
        link.TelegramFirstName = message.From?.FirstName ?? link.TelegramFirstName;
        link.TelegramLastName = message.From?.LastName ?? link.TelegramLastName;

        (Communication Communication, Contact Contact)? created = null;
        if (message.Contact is not null)
        {
            await HandleSharedContactAsync(account, link, message.Contact, cancellationToken);
        }
        else if (message.Text == "/start")
        {
            var botToken = tokenCipher.Decrypt(account.EncryptedBotToken);
            await client.SendMessageWithContactRequestAsync(botToken, message.Chat.Id, WelcomeMessage, ContactButtonText, cancellationToken);
        }
        else if (!string.IsNullOrEmpty(message.Text) || HasMedia(message))
        {
            created = await HandlePlainTextAsync(account, link, message, cancellationToken);
        }

        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        if (created is not null)
        {
            var (communication, contact) = created.Value;
            await notifier.NotifyNewCommunicationAsync(communication.CompanyId, contact.BranchId, CommunicationDtoMapper.ToDto(communication, contact), cancellationToken);

            if (contact.OwnerId is not null)
            {
                var contactName = $"{contact.FirstName} {contact.LastName}".Trim();
                await notifications.NotifyAsync(communication.CompanyId, contact.OwnerId, NotificationType.NewMessage,
                    "New Telegram message", $"{contactName}: {InboundMessagePreview.Truncate(communication.Content)}", "Contact", contact.Id, cancellationToken);
            }

            if (events is not null)
            {
                await events.MessageAsync("MessageCreated", communication.CompanyId, communication.Id, cancellationToken);
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ inbound edits / reactions / button presses

    private async Task<Conversation?> FindConversationAsync(TelegramAccount account, long chatId, CancellationToken cancellationToken) =>
        await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(
            c => c.CompanyId == account.CompanyId && c.Channel == CommunicationChannel.Telegram
                && c.ChannelAccountId == account.Id && c.ExternalThreadId == chatId.ToString(), cancellationToken);

    private async Task<Communication?> FindMessageAsync(Conversation conversation, long messageId, CancellationToken cancellationToken)
    {
        var providerId = messageId.ToString();
        return await db.Communications.IgnoreQueryFilters().FirstOrDefaultAsync(
            m => m.CompanyId == conversation.CompanyId && m.ConversationId == conversation.Id && m.ProviderMessageId == providerId, cancellationToken);
    }

    // The customer edited a message they sent: keep the old text in the edit history, show the new one.
    private async Task<bool> HandleEditedAsync(TelegramAccount account, TelegramMessage edited, CancellationToken cancellationToken)
    {
        var text = edited.Text ?? edited.Caption;
        var conversation = await FindConversationAsync(account, edited.Chat.Id, cancellationToken);
        var message = conversation is null || text is null ? null : await FindMessageAsync(conversation, edited.MessageId, cancellationToken);
        if (conversation is null || message is null || message.DeletedAt is not null || message.Content == text)
        {
            return true;
        }

        db.CommunicationEdits.Add(new CommunicationEdit { CompanyId = account.CompanyId, CommunicationId = message.Id, PreviousContent = message.Content });
        message.Content = text;
        message.EditedAt = edited.EditDate is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : DateTime.UtcNow;
        if (conversation.LastMessageId == message.Id)
        {
            conversation.LastMessagePreview = InboundMessagePreview.Truncate(text);
        }

        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        if (events is not null)
        {
            await events.MessageAsync("MessageUpdated", account.CompanyId, message.Id, cancellationToken);
        }

        return true;
    }

    // The customer's reactions on a message replace their previous ones (Telegram sends the full new list).
    private async Task<bool> HandleReactionAsync(TelegramAccount account, TelegramMessageReaction reaction, CancellationToken cancellationToken)
    {
        if (reaction.User is null)
        {
            return true; // reaction on behalf of a channel/anonymous admin - nothing to attribute
        }

        var conversation = await FindConversationAsync(account, reaction.Chat.Id, cancellationToken);
        var message = conversation is null ? null : await FindMessageAsync(conversation, reaction.MessageId, cancellationToken);
        if (message is null)
        {
            return true;
        }

        var sender = reaction.User.Id.ToString();
        var emojis = (reaction.NewReaction ?? []).Where(r => r.Type == "emoji" && !string.IsNullOrEmpty(r.Emoji)).Select(r => r.Emoji!).Distinct().ToList();
        var existing = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.ExternalSenderId == sender).ToListAsync(cancellationToken);
        db.MessageReactions.RemoveRange(existing.Where(r => !emojis.Contains(r.Emoji)));
        foreach (var emoji in emojis.Where(e => existing.All(r => r.Emoji != e)))
        {
            db.MessageReactions.Add(new MessageReaction { CompanyId = account.CompanyId, CommunicationId = message.Id, ExternalSenderId = sender, Emoji = emoji });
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

    // A button press: acknowledge it to Telegram (otherwise the button spins) and keep it in the thread as an
    // inbound message carrying the button's label, so staff see what the customer chose.
    private async Task<bool> HandleCallbackAsync(TelegramAccount account, TelegramCallbackQuery callback, CancellationToken cancellationToken)
    {
        try
        {
            await client.AnswerCallbackQueryAsync(tokenCipher.Decrypt(account.EncryptedBotToken), callback.Id, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            logger.LogInformation(ex, "Telegram answerCallbackQuery failed");
        }

        if (callback.Message is null)
        {
            return true;
        }

        var conversation = await FindConversationAsync(account, callback.Message.Chat.Id, cancellationToken);
        if (conversation is null)
        {
            return true;
        }

        var original = await FindMessageAsync(conversation, callback.Message.MessageId, cancellationToken);
        var label = callback.Data ?? string.Empty;
        if (original?.ButtonsJson is not null)
        {
            try
            {
                var rows = JsonSerializer.Deserialize<List<List<MessageButtonDto>>>(original.ButtonsJson, ConversationsService.ButtonJson);
                label = rows?.SelectMany(r => r).FirstOrDefault(b => b.CallbackData == callback.Data)?.Text ?? label;
            }
            catch (JsonException)
            {
                // keep the raw callback data
            }
        }

        var providerId = "cb:" + callback.Id;
        if (await db.Communications.IgnoreQueryFilters().AnyAsync(m => m.CompanyId == account.CompanyId && m.ConversationId == conversation.Id && m.ProviderMessageId == providerId, cancellationToken))
        {
            return true;
        }

        var communication = new Communication
        {
            CompanyId = account.CompanyId,
            ContactId = conversation.ContactId,
            Channel = CommunicationChannel.Telegram,
            Direction = CommunicationDirection.Inbound,
            Content = label,
            ProviderMessageId = providerId,
            Status = CommunicationStatus.Received,
            ReplyToCommunicationId = original?.Id,
            SenderExternalId = callback.From.Id.ToString(),
        };
        db.Communications.Add(communication);
        ConversationWriter.Record(conversation, communication);

        if (!await InboundPersistence.TrySaveAsync(db, uniqueViolations, cancellationToken))
        {
            return false;
        }

        if (events is not null)
        {
            await events.MessageAsync("MessageCreated", account.CompanyId, communication.Id, cancellationToken);
        }

        return true;
    }

    public async Task<IReadOnlyList<TelegramChatLinkDto>> ListChatLinksAsync(string companyId, bool? onlyUnlinked, CancellationToken cancellationToken = default)
    {
        var query = db.TelegramChatLinks.Where(l => l.CompanyId == companyId);
        if (onlyUnlinked == true)
        {
            query = query.Where(l => l.ContactId == null);
        }

        var links = await query.OrderByDescending(l => l.CreatedAt).ToListAsync(cancellationToken);
        return links.Select(ToDto).ToList();
    }

    public async Task<TelegramChatLinkDto> LinkChatToContactAsync(string companyId, string chatLinkId, LinkTelegramChatToContactRequest request, CancellationToken cancellationToken = default)
    {
        var link = await db.TelegramChatLinks.SingleOrDefaultAsync(l => l.Id == chatLinkId && l.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Telegram chat link not found");

        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        await ConversationWriter.LinkContactAsync(db, companyId, link.ConversationId, contact.Id, cancellationToken);
        link.ContactId = contact.Id;
        link.LinkMethod = TelegramLinkMethod.ManuallyLinked;
        link.LinkedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);

        return ToDto(link);
    }

    private async Task HandleSharedContactAsync(TelegramAccount account, TelegramChatLink link, TelegramContact sharedContact, CancellationToken cancellationToken)
    {
        var normalizedPhone = WhatsAppPhoneNumberNormalizer.Normalize(sharedContact.PhoneNumber);
        link.PhoneNumber = normalizedPhone;

        var candidates = await db.Contacts
            .Where(c => c.CompanyId == account.CompanyId && c.Phone != null)
            .ToListAsync(cancellationToken);

        var matchedContact = candidates.FirstOrDefault(c => WhatsAppPhoneNumberNormalizer.Normalize(c.Phone!) == normalizedPhone);

        if (matchedContact is not null)
        {
            await ConversationWriter.LinkContactAsync(db, account.CompanyId, link.ConversationId, matchedContact.Id, cancellationToken);
            link.ContactId = matchedContact.Id;
            link.LinkMethod = TelegramLinkMethod.AutoMatchedByPhone;
            link.LinkedAt = DateTime.UtcNow;
        }
    }

    private async Task<(Communication Communication, Contact Contact)?> HandlePlainTextAsync(TelegramAccount account, TelegramChatLink link, TelegramMessage message, CancellationToken cancellationToken)
    {
        var providerMessageId = message.MessageId.ToString();
        var alreadyProcessed = await db.Communications.AnyAsync(c => c.ProviderMessageId == providerMessageId, cancellationToken);
        if (alreadyProcessed)
        {
            return null;
        }

        Contact contact;
        if (link.ContactId is null)
        {
            // No phone-matched Contact exists for this chat - rather than dropping the message
            // (previously only link.LastMessagePreview was updated and it never reached
            // /communications), create a Contact so the conversation shows up immediately and
            // nothing is lost while waiting for a manual link.
            contact = CreateAutoContact(account.CompanyId, link);
            db.Contacts.Add(contact);
            link.ContactId = contact.Id;
            link.LinkMethod = TelegramLinkMethod.AutoCreated;
            link.LinkedAt = DateTime.UtcNow;
            logger.LogInformation(
                "Telegram webhook: auto-created contact {ContactId} for chat {ChatId}", contact.Id, link.ChatId);
        }
        else
        {
            var existingContact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == link.ContactId, cancellationToken);
            if (existingContact is null)
            {
                return null;
            }
            contact = existingContact;
        }

        var communication = new Communication
        {
            CompanyId = account.CompanyId,
            ContactId = link.ContactId,
            Channel = CommunicationChannel.Telegram,
            Direction = CommunicationDirection.Inbound,
            Content = message.Text ?? message.Caption ?? string.Empty,
            ProviderMessageId = providerMessageId,
            Status = CommunicationStatus.Received,
            Timestamp = DateTimeOffset.FromUnixTimeSeconds(message.Date).UtcDateTime,
            SenderExternalId = message.From?.Id.ToString(),
        };
        await AttachMediaAsync(account, message, communication, cancellationToken);
        db.Communications.Add(communication);

        // The conversation lives on the bot that ACTUALLY received this webhook (known from the webhook
        // secret), not on whichever bot is oldest. Saved together with the message below.
        var conversation = await ConversationWriter.FindOrAddAsync(
            db, account.CompanyId, CommunicationChannel.Telegram, account.Id, message.Chat.Id.ToString(), contact.Id, adoptLegacy: false, cancellationToken);
        link.ConversationId = conversation.Id;
        ConversationWriter.Record(conversation, communication);

        // Identity straight from update.from; the avatar is fetched later by ProfileRefreshService.
        conversation.ExternalUsername = link.TelegramUsername ?? conversation.ExternalUsername;
        var fullName = string.Join(' ', new[] { link.TelegramFirstName, link.TelegramLastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        conversation.ExternalDisplayName = fullName.Length > 0 ? fullName : conversation.ExternalDisplayName;

        return (communication, contact);
    }

    private static bool HasMedia(TelegramMessage m) =>
        m.Photo is { Count: > 0 } || m.Document is not null || m.Voice is not null || m.Video is not null || m.Audio is not null
        || m.Sticker is not null || m.VideoNote is not null || m.Animation is not null;

    // Copies the customer's file(s) into our storage (Bot API: getFile, max 20 MB). Too-big / failed downloads keep a
    // placeholder row carrying the file_id.
    private async Task AttachMediaAsync(TelegramAccount account, TelegramMessage message, Communication communication, CancellationToken cancellationToken)
    {
        if (media is null || !HasMedia(message))
        {
            return;
        }

        var items = new List<(MessageAttachmentType Type, string FileId, string Mime, string? Name, int? Duration, int? Width, int? Height)>();
        if (message.Photo is { Count: > 0 } photo)
        {
            var largest = photo[^1];
            items.Add((MessageAttachmentType.Image, largest.FileId, "image/jpeg", null, null, largest.Width, largest.Height));
        }

        void Add(TelegramFileRef? f, MessageAttachmentType type, string defaultMime)
        {
            if (f is not null)
            {
                items.Add((type, f.FileId, f.MimeType ?? defaultMime, f.FileName, f.Duration, f.Width, f.Height));
            }
        }

        Add(message.Document, MessageAttachmentType.File, "application/octet-stream");
        Add(message.Voice, MessageAttachmentType.Voice, "audio/ogg");
        Add(message.Video, MessageAttachmentType.Video, "video/mp4");
        Add(message.Audio, MessageAttachmentType.Audio, "audio/mpeg");
        Add(message.VideoNote, MessageAttachmentType.Video, "video/mp4");
        Add(message.Animation, MessageAttachmentType.Video, "video/mp4");
        if (message.Sticker is { } sticker)
        {
            // .tgs (animated) and .webm (video) stickers keep their native formats.
            var mime = sticker.IsAnimated == true ? "application/x-tgsticker" : sticker.IsVideo == true ? "video/webm" : "image/webp";
            items.Add((MessageAttachmentType.Sticker, sticker.FileId, mime, null, null, sticker.Width, sticker.Height));
        }

        var botToken = tokenCipher.Decrypt(account.EncryptedBotToken);
        foreach (var item in items)
        {
            TelegramDownloadedFile? file = null;
            try
            {
                file = await client.DownloadFileAsync(botToken, item.FileId, 20L * 1024 * 1024, cancellationToken);
            }
            catch (ExternalServiceException ex)
            {
                logger.LogInformation(ex, "Telegram media download failed (type {Type})", item.Type);
            }

            communication.Attachments.Add(await media.SaveAsync(account.CompanyId, item.Type, file?.Content, item.Mime, item.Name ?? file?.FileName,
                item.Duration, item.Width, item.Height, item.FileId, cancellationToken));
        }
    }

    private static Contact CreateAutoContact(string companyId, TelegramChatLink link)
    {
        var (firstName, lastName) = ResolveAutoContactName(link);
        return new Contact
        {
            CompanyId = companyId,
            NameSource = NameSource.Auto,
            FirstName = firstName,
            LastName = lastName,
            Phone = link.PhoneNumber,
        };
    }

    private static (string FirstName, string? LastName) ResolveAutoContactName(TelegramChatLink link)
    {
        if (!string.IsNullOrWhiteSpace(link.TelegramFirstName))
        {
            return (link.TelegramFirstName, link.TelegramLastName);
        }
        if (!string.IsNullOrWhiteSpace(link.TelegramUsername))
        {
            return ($"@{link.TelegramUsername}", null);
        }
        return ($"Telegram {link.ChatId}", null);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static TelegramAccountDto ToDto(TelegramAccount a) => new(a.Id, a.CompanyId, a.BotUsername, a.IsActive, a.CreatedAt);

    private static TelegramChatLinkDto ToDto(TelegramChatLink l) => new(
        l.Id, l.CompanyId, l.ContactId, l.ChatId, l.TelegramUserId, l.TelegramUsername,
        l.TelegramFirstName, l.TelegramLastName, l.PhoneNumber, l.LinkMethod, l.LinkedAt, l.LastMessagePreview, l.CreatedAt);
}
