using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// The write-path half of the conversation model: every place that stores a Communication calls
// FindOrAddAsync + Record so the message, its Conversation and Conversation.LastMessage* are saved by
// the caller's SINGLE SaveChanges (one transaction). Nothing here saves.
//
// Concurrency: two deliveries that both create the same new conversation collide on the unique
// (company, channel, account, thread) index at SaveChanges; for inbound events that surfaces as a
// unique violation, which InboundPersistence turns into "re-run once against fresh state" - the
// re-run then finds the winner's conversation.
public static class ConversationWriter
{
    public const string LegacyAccount = "legacy";
    public const string ManualAccount = "manual";

    // Finds the conversation for a thread on a connected account, or adds a new one to the change
    // tracker. Queries ignore the user-visibility filter on purpose: this is system bookkeeping, always
    // constrained by an explicit CompanyId, and must also see unlinked (owner/admin-only) conversations
    // or it would try to insert a duplicate.
    //
    // contactId: the CRM contact this message belongs to.
    //  * a conversation with no contact yet is adopted by it (the chat just got linked);
    //  * a conversation that already belongs to a DIFFERENT contact is never reused (e.g. two contacts
    //    sharing one phone) - the newer contact gets its own thread 'legacy:{contactId}';
    //  * adoptLegacy: also reuse the contact's backfilled conversation on the same channel whose account
    //    could not be determined back then ('legacy'), instead of starting a second thread.
    public static async Task<Conversation> FindOrAddAsync(
        IAppDbContext db,
        string companyId,
        CommunicationChannel channel,
        string channelAccountId,
        string externalThreadId,
        string? contactId,
        bool adoptLegacy,
        CancellationToken cancellationToken)
    {
        var thread = externalThreadId;
        var found = await FindAsync(db, companyId, channel, channelAccountId, thread, cancellationToken)
                    ?? await AdoptUnattributedAsync(db, companyId, channel, channelAccountId, thread, cancellationToken);

        if (found is not null)
        {
            if (contactId is null || found.ContactId == contactId)
            {
                return found;
            }

            if (found.ContactId is null)
            {
                found.ContactId = contactId;
                return found;
            }

            thread = "legacy:" + contactId;
            var own = await FindAsync(db, companyId, channel, channelAccountId, thread, cancellationToken);
            if (own is not null)
            {
                return own;
            }
        }

        if (contactId is not null && (adoptLegacy || found is not null))
        {
            var adopted = await FindForContactAsync(db, companyId, channel, channelAccountId, contactId, cancellationToken);
            if (adopted is not null)
            {
                return adopted;
            }
        }

        var conversation = new Conversation
        {
            CompanyId = companyId,
            ContactId = contactId,
            Channel = channel,
            ChannelAccountId = channelAccountId,
            ExternalThreadId = thread,
        };
        db.Conversations.Add(conversation);
        return conversation;
    }

    // Outbound sends reuse the conversation the chat link already points at (so a reply always lands in
    // the thread the customer is in); only a link without one falls back to the natural key.
    public static async Task<Conversation> ResolveForLinkAsync(
        IAppDbContext db,
        string companyId,
        string? linkConversationId,
        CommunicationChannel channel,
        string channelAccountId,
        string externalThreadId,
        string contactId,
        CancellationToken cancellationToken)
    {
        if (linkConversationId is not null)
        {
            var existing = db.Conversations.Local.FirstOrDefault(c => c.Id == linkConversationId && c.CompanyId == companyId)
                ?? await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == linkConversationId && c.CompanyId == companyId, cancellationToken);
            if (existing is not null)
            {
                if (existing.ContactId is null)
                {
                    existing.ContactId = contactId;
                }

                // A chat opened before its account was known (empty / "legacy" account) is moved onto the
                // account that actually sends now - otherwise the customer's reply, which arrives on that
                // account, would not find it and would start a second chat.
                if (IsUnattributed(existing.ChannelAccountId) && !IsUnattributed(channelAccountId) && existing.ExternalThreadId == externalThreadId)
                {
                    var real = await FindAsync(db, companyId, channel, channelAccountId, externalThreadId, cancellationToken);
                    if (real is not null && real.Id != existing.Id)
                    {
                        return real;
                    }

                    existing.ChannelAccountId = channelAccountId;
                }

                return existing;
            }
        }

        return await FindOrAddAsync(db, companyId, channel, channelAccountId, externalThreadId, contactId, adoptLegacy: false, cancellationToken);
    }

    // OUTBOUND ONLY. A send calls the provider before saving, and a provider call cannot be repeated. If
    // a brand-new conversation were only saved together with the message, two first sends racing on it
    // would make the loser fail AFTER its message already went out - the record would be lost. So a NEW
    // conversation is saved first (its own tiny transaction); the loser of that race detaches its copy
    // and re-resolves, which now finds the winner's row. The message and LastMessage* are still saved
    // together afterwards. Inbound events don't need this: their whole unit of work is retried.
    public static async Task<Conversation> EnsureSavedAsync(
        IAppDbContext db,
        IUniqueViolationDetector uniqueViolations,
        Func<Task<Conversation>> resolve,
        CancellationToken cancellationToken)
    {
        var conversation = await resolve();
        var entry = db.ChangeTracker.Entries<Conversation>().FirstOrDefault(e => ReferenceEquals(e.Entity, conversation));
        if (entry is null || entry.State != EntityState.Added)
        {
            return conversation;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return conversation;
        }
        catch (DbUpdateException ex) when (uniqueViolations.IsUniqueViolation(ex))
        {
            entry.State = EntityState.Detached;
            return await resolve();
        }
    }

    // Attaches the message to the conversation and advances LastMessage* - but only forwards, so a
    // late-arriving older message never rewinds the conversation list preview.
    public static void Record(Conversation conversation, Communication message)
    {
        message.ConversationId = conversation.Id;
        message.Conversation = conversation;

        if (conversation.LastMessageAt is null || message.Timestamp >= conversation.LastMessageAt)
        {
            conversation.LastMessageId = message.Id;
            conversation.LastMessageAt = message.Timestamp;
            conversation.LastMessagePreview = InboundMessagePreview.For(message);
        }
    }

    // A chat link just got (re)linked to a contact: the conversation follows it, and so does the history
    // stored in it - otherwise the thread and its messages would belong to different contacts (and
    // different branches). From here on normal contact-branch scoping applies to the conversation.
    public static async Task LinkContactAsync(IAppDbContext db, string companyId, string? conversationId, string contactId, CancellationToken cancellationToken)
    {
        if (conversationId is null)
        {
            return;
        }

        var conversation = db.Conversations.Local.FirstOrDefault(c => c.Id == conversationId && c.CompanyId == companyId)
            ?? await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken);
        if (conversation is null || conversation.ContactId == contactId)
        {
            return;
        }

        conversation.ContactId = contactId;
        var messages = await db.Communications.IgnoreQueryFilters()
            .Where(m => m.ConversationId == conversationId && m.CompanyId == companyId && m.ContactId != contactId)
            .ToListAsync(cancellationToken);
        foreach (var message in messages)
        {
            message.ContactId = contactId;
        }
    }

    // The account a legacy Instagram/Telegram thread without a recorded account belongs to - same rule
    // as the backfill migration (oldest ACTIVE account of the company), so both land in one conversation.
    public static async Task<string> OldestActiveInstagramAccountIdAsync(IAppDbContext db, string companyId, CancellationToken cancellationToken) =>
        await db.InstagramAccounts.IgnoreQueryFilters().Where(a => a.CompanyId == companyId)
            .OrderByDescending(a => a.IsActive).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Id).FirstOrDefaultAsync(cancellationToken) ?? LegacyAccount;

    private static bool IsUnattributed(string? accountId) => string.IsNullOrEmpty(accountId) || accountId == LegacyAccount;

    // The same thread stored without a known account (empty or "legacy"): it is the same chat, so it is
    // taken over by the account the message really came through instead of opening a second one.
    private static async Task<Conversation?> AdoptUnattributedAsync(
        IAppDbContext db, string companyId, CommunicationChannel channel, string channelAccountId, string thread, CancellationToken cancellationToken)
    {
        if (IsUnattributed(channelAccountId) || channel is CommunicationChannel.ManualNote)
        {
            return null;
        }

        var orphan = db.Conversations.Local.FirstOrDefault(c => c.CompanyId == companyId && c.Channel == channel && c.ExternalThreadId == thread
                                                                 && (c.ChannelAccountId == "" || c.ChannelAccountId == LegacyAccount))
            ?? await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(
                c => c.CompanyId == companyId && c.Channel == channel && c.ExternalThreadId == thread
                     && (c.ChannelAccountId == "" || c.ChannelAccountId == LegacyAccount), cancellationToken);
        if (orphan is not null)
        {
            orphan.ChannelAccountId = channelAccountId;
        }

        return orphan;
    }

    private static async Task<Conversation?> FindAsync(
        IAppDbContext db, string companyId, CommunicationChannel channel, string channelAccountId, string thread, CancellationToken cancellationToken) =>
        db.Conversations.Local.FirstOrDefault(c => c.CompanyId == companyId && c.Channel == channel && c.ChannelAccountId == channelAccountId && c.ExternalThreadId == thread)
        ?? await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync(
            c => c.CompanyId == companyId && c.Channel == channel && c.ChannelAccountId == channelAccountId && c.ExternalThreadId == thread, cancellationToken);

    private static async Task<Conversation?> FindForContactAsync(
        IAppDbContext db, string companyId, CommunicationChannel channel, string channelAccountId, string contactId, CancellationToken cancellationToken)
    {
        var local = db.Conversations.Local
            .Where(c => c.CompanyId == companyId && c.Channel == channel && c.ContactId == contactId
                        && (c.ChannelAccountId == LegacyAccount || c.ChannelAccountId == channelAccountId))
            .OrderBy(c => c.ChannelAccountId == channelAccountId ? 0 : 1).ThenBy(c => c.CreatedAt)
            .FirstOrDefault();
        if (local is not null)
        {
            return local;
        }

        return await db.Conversations.IgnoreQueryFilters()
            .Where(c => c.CompanyId == companyId && c.Channel == channel && c.ContactId == contactId
                        && (c.ChannelAccountId == LegacyAccount || c.ChannelAccountId == channelAccountId))
            .OrderBy(c => c.ChannelAccountId == channelAccountId ? 0 : 1).ThenBy(c => c.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
