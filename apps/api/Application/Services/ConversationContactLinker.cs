using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public interface IConversationContactLinker
{
    Task<ConversationDto> LinkAsync(string companyId, string userId, string conversationId, string contactId, CancellationToken cancellationToken = default);
    Task<ConversationContactDto> CreateAndLinkAsync(string companyId, string userId, Role role, string? branchId, string conversationId, CreateConversationContactRequest request, CancellationToken cancellationToken = default);
}

// Links ANY conversation (Telegram, Instagram, WhatsApp, SMS, Email) to a contact, keyed by the conversation id the
// frontend already has. Telegram / Instagram threads also own a chat-link row, so those go through the existing
// link-contact paths (they keep the link row, link method and Instagram preview backfill consistent).
public class ConversationContactLinker(
    IAppDbContext db,
    IConversationsService conversations,
    IContactsService contacts,
    IFileStorageService storage,
    IChatEventPublisher? events = null,
    ITelegramService? telegram = null,
    IInstagramService? instagram = null) : IConversationContactLinker
{
    public async Task<ConversationDto> LinkAsync(string companyId, string userId, string conversationId, string contactId, CancellationToken cancellationToken = default)
    {
        var conversation = await db.Conversations.SingleOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Conversation not found");

        if (conversation.Channel == CommunicationChannel.ManualNote)
        {
            throw new CodedAppException("conversation_not_linkable", "Notes belong to their contact and cannot be moved to another one.", 422);
        }

        // Goes through the contact branch filter: a contact the caller may not see is a 404.
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == contactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        if (conversation.ContactId != contact.Id)
        {
            var handled = false;
            if (conversation.Channel == CommunicationChannel.Telegram && telegram is not null)
            {
                var linkId = await db.TelegramChatLinks.Where(l => l.CompanyId == companyId && l.ConversationId == conversation.Id).Select(l => l.Id).FirstOrDefaultAsync(cancellationToken);
                if (linkId is not null)
                {
                    await telegram.LinkChatToContactAsync(companyId, linkId, new LinkTelegramChatToContactRequest(contact.Id), cancellationToken);
                    handled = true;
                }
            }
            else if (conversation.Channel == CommunicationChannel.Instagram && instagram is not null)
            {
                var linkId = await db.InstagramConversationLinks.Where(l => l.CompanyId == companyId && l.ConversationId == conversation.Id).Select(l => l.Id).FirstOrDefaultAsync(cancellationToken);
                if (linkId is not null)
                {
                    await instagram.LinkConversationToContactAsync(companyId, linkId, new LinkInstagramConversationToContactRequest(contact.Id), cancellationToken);
                    handled = true;
                }
            }

            if (!handled)
            {
                await ConversationWriter.LinkContactAsync(db, companyId, conversation.Id, contact.Id, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            await PublishAsync(companyId, conversation.Id, cancellationToken);
        }

        return await conversations.GetAsync(companyId, userId, conversationId, cancellationToken);
    }

    public async Task<ConversationContactDto> CreateAndLinkAsync(string companyId, string userId, Role role, string? branchId, string conversationId, CreateConversationContactRequest request, CancellationToken cancellationToken = default)
    {
        // Fail on a missing / unlinkable conversation BEFORE creating anything.
        var conversation = await db.Conversations.SingleOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Conversation not found");
        if (conversation.Channel == CommunicationChannel.ManualNote)
        {
            throw new CodedAppException("conversation_not_linkable", "Notes belong to their contact and cannot be moved to another one.", 422);
        }

        var contact = await contacts.CreateAsync(companyId,
            new CreateContactRequest(request.FirstName.Trim(), request.LastName?.Trim(), request.Email?.Trim(), request.Phone?.Trim(), null, null, null, null, null),
            role, branchId, cancellationToken);

        var linked = await LinkAsync(companyId, userId, conversationId, contact.Id, cancellationToken);
        return new ConversationContactDto(linked, contact);
    }

    private async Task PublishAsync(string companyId, string conversationId, CancellationToken cancellationToken)
    {
        if (events is null)
        {
            return;
        }

        var conversation = await db.Conversations.SingleAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken);
        var contact = conversation.ContactId is null ? null : await db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == companyId, cancellationToken);
        var last = conversation.LastMessageId is null ? null : await db.Communications.FirstOrDefaultAsync(m => m.Id == conversation.LastMessageId && m.CompanyId == companyId, cancellationToken);
        await events.ConversationAsync("ConversationUpdated", companyId, conversation.Id, ConversationsService.ToUpdateDto(conversation, contact, last, storage), cancellationToken);
    }
}
