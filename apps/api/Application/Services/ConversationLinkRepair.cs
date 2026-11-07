using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public record ConversationLinkRepairResult(int Reattached, int ResolvedViaContactLink, int ReadOnly);

public interface IConversationLinkRepair
{
    Task<ConversationLinkRepairResult> RunAsync(CancellationToken cancellationToken = default);
}

// One idempotent pass over Telegram conversations whose thread is a backfill placeholder ('legacy:{contactId}'):
//  * the contact's chat link has no conversation yet  -> the link is attached to this conversation and the thread becomes the
//    chat id (a real channel link again);
//  * the chat already belongs to another conversation (the legacy one is a duplicate thread of the same chat) -> nothing is
//    moved; sends are routed through the contact's chat link (ConversationSendability.ResolveTelegramLink);
//  * no chat link at all -> the conversation is reported read-only (ConversationDto.CanSend = false).
public class ConversationLinkRepair(IAppDbContext db) : IConversationLinkRepair
{
    public async Task<ConversationLinkRepairResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var legacy = await db.Conversations.IgnoreQueryFilters()
            .Where(c => c.Channel == CommunicationChannel.Telegram && c.ExternalThreadId.StartsWith("legacy:") && c.ContactId != null)
            .ToListAsync(cancellationToken);
        if (legacy.Count == 0)
        {
            return new(0, 0, 0);
        }

        var companyIds = legacy.Select(c => c.CompanyId).Distinct().ToList();
        var links = await db.TelegramChatLinks.IgnoreQueryFilters().Where(l => companyIds.Contains(l.CompanyId) && l.ContactId != null).ToListAsync(cancellationToken);
        var taken = await db.Conversations.IgnoreQueryFilters()
            .Where(c => c.Channel == CommunicationChannel.Telegram && companyIds.Contains(c.CompanyId))
            .Select(c => new { c.CompanyId, c.ChannelAccountId, c.ExternalThreadId }).ToListAsync(cancellationToken);
        var takenKeys = taken.Select(t => (t.CompanyId, t.ChannelAccountId, t.ExternalThreadId)).ToHashSet();

        int reattached = 0, viaContact = 0, readOnly = 0;
        foreach (var conversation in legacy)
        {
            var companyLinks = links.Where(l => l.CompanyId == conversation.CompanyId).ToList();
            var link = ConversationSendability.ResolveTelegramLink(conversation, companyLinks, out var chatId);
            if (chatId is null)
            {
                readOnly++;
                continue;
            }

            var key = (conversation.CompanyId, conversation.ChannelAccountId, chatId.Value.ToString());
            if (link is { ConversationId: null } && !takenKeys.Contains(key))
            {
                link.ConversationId = conversation.Id;
                takenKeys.Remove((conversation.CompanyId, conversation.ChannelAccountId, conversation.ExternalThreadId));
                conversation.ExternalThreadId = key.Item3;
                takenKeys.Add(key);
                reattached++;
            }
            else
            {
                viaContact++;
            }
        }

        if (reattached > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new(reattached, viaContact, readOnly);
    }
}
