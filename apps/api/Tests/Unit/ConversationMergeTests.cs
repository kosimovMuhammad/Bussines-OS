using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// POST /conversations/{id}/merge-into/{targetId}: fold a duplicate thread into the surviving one.
public class ConversationMergeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb db = new();
    private readonly Company company;
    private readonly Company otherCompany;
    private readonly User admin;
    private readonly User agent;
    private readonly Contact anna;
    private readonly ConversationMergeService merger;

    public ConversationMergeTests()
    {
        company = db.Add(new Company { Name = "Acme" });
        otherCompany = db.Add(new Company { Name = "Other" });
        admin = db.Add(new User { CompanyId = company.Id, Name = "Admin", Email = "a@x.test", Role = Role.Admin });
        agent = db.Add(new User { CompanyId = company.Id, Name = "Agent", Email = "b@x.test", Role = Role.Owner });
        anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var storage = new FakeFileStorageService();
        var conversations = new ConversationsService(db.Context, storage, new SqliteUniqueViolationDetector());
        merger = new ConversationMergeService(db.Context, conversations, storage);
    }

    public void Dispose() => db.Dispose();

    private Conversation Conv(string thread, CommunicationChannel channel = CommunicationChannel.Telegram, string? companyId = null, string? contactId = "anna")
    {
        var cid = contactId == "anna" ? anna.Id : contactId;
        var c = db.Add(new Conversation { CompanyId = companyId ?? company.Id, Channel = channel, ChannelAccountId = "acct", ExternalThreadId = thread, ContactId = cid });
        return c;
    }

    private Communication Msg(Conversation c, int minute, string text, CommunicationDirection dir = CommunicationDirection.Inbound, string? providerId = null)
    {
        var m = new Communication
        {
            CompanyId = c.CompanyId, ContactId = c.ContactId ?? anna.Id, ConversationId = c.Id, Channel = c.Channel, Direction = dir,
            Content = text, Timestamp = T0.AddMinutes(minute), ProviderMessageId = providerId,
            Status = dir == CommunicationDirection.Inbound ? CommunicationStatus.Received : CommunicationStatus.Sent,
        };
        db.Context.Communications.Add(m);
        db.Context.SaveChanges();
        return m;
    }

    private void Recorded(Conversation c, Communication last)
    {
        c.LastMessageId = last.Id;
        c.LastMessageAt = last.Timestamp;
        c.LastMessagePreview = last.Content;
        db.Context.SaveChanges();
    }

    private void MarkRead(Conversation c, User u, Communication? upTo) =>
        db.Add(new ConversationReadState { ConversationId = c.Id, UserId = u.Id, CompanyId = company.Id, LastReadMessageId = upTo?.Id });

    [Fact]
    public async Task Moves_all_messages_keeps_order_recomputes_last_message_and_archives_the_source()
    {
        var target = Conv("8095703826");
        var source = Conv("legacy:" + anna.Id);
        var t1 = Msg(target, 1, "t1");
        var s2 = Msg(source, 2, "s2");
        var t3 = Msg(target, 3, "t3");
        var s4 = Msg(source, 4, "s4-newest");
        Recorded(target, t3);
        Recorded(source, s4);

        var result = await merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id);

        Assert.Equal(2, result.MovedMessages);
        var ids = await db.Context.Communications.Where(m => m.ConversationId == target.Id).OrderBy(m => m.Timestamp).ThenBy(m => m.Id).Select(m => m.Content).ToListAsync();
        Assert.Equal(["t1", "s2", "t3", "s4-newest"], ids);
        Assert.Equal(0, await db.Context.Communications.CountAsync(m => m.ConversationId == source.Id));

        db.Context.ChangeTracker.Clear();
        var t = await db.Context.Conversations.SingleAsync(c => c.Id == target.Id);
        Assert.Equal(s4.Id, t.LastMessageId);
        Assert.Equal(s4.Timestamp, t.LastMessageAt);
        Assert.Equal("s4-newest", t.LastMessagePreview);

        var s = await db.Context.Conversations.SingleAsync(c => c.Id == source.Id);
        Assert.True(s.IsArchived);
        Assert.Null(s.LastMessageId);
        Assert.Null(s.LastMessageAt);
        Assert.Null(s.LastMessagePreview);
        Assert.Equal(target.Id, result.Target.Id);
        Assert.Equal(source.Id, result.ArchivedConversationId);
    }

    [Fact]
    public async Task Never_hard_deletes_the_source()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");
        Msg(source, 1, "x");

        await merger.MergeAsync(company.Id, admin.Id, Role.Owner, source.Id, target.Id);

        Assert.True(await db.Context.Conversations.IgnoreQueryFilters().AnyAsync(c => c.Id == source.Id));
    }

    [Fact]
    public async Task Read_state_uses_the_earlier_marker_when_both_threads_have_one_and_moves_a_source_only_state()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");
        var t1 = Msg(target, 1, "t1");
        var s2 = Msg(source, 2, "s2");
        var t5 = Msg(target, 5, "t5");
        var s6 = Msg(source, 6, "s6");
        // admin: read target up to t5 (min 5) and source up to s2 (min 2) -> earlier = s2.
        MarkRead(target, admin, t5);
        MarkRead(source, admin, s2);
        // agent: only has a state on the source (read up to s6).
        MarkRead(source, agent, s6);
        db.Context.SaveChanges();

        var result = await merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id);

        Assert.Equal(2, result.MergedReadStates);
        db.Context.ChangeTracker.Clear();
        var states = await db.Context.ConversationReadStates.Where(r => r.CompanyId == company.Id).ToListAsync();
        Assert.DoesNotContain(states, r => r.ConversationId == source.Id);
        Assert.Equal(s2.Id, states.Single(r => r.UserId == admin.Id && r.ConversationId == target.Id).LastReadMessageId);
        Assert.Equal(s6.Id, states.Single(r => r.UserId == agent.Id && r.ConversationId == target.Id).LastReadMessageId);

        // unread for admin after the merge = inbound messages after s2 (t5, s6); t1 is before the marker.
        Assert.Equal(2, result.Target.UnreadCount);
        Assert.NotEqual(t1.Id, states.Single(r => r.UserId == admin.Id).LastReadMessageId);
    }

    [Fact]
    public async Task A_null_marker_on_either_side_means_everything_stays_unread()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");
        var t1 = Msg(target, 1, "t1");
        Msg(source, 2, "s2");
        MarkRead(target, admin, t1);
        MarkRead(source, admin, null);
        db.Context.SaveChanges();

        await merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id);

        db.Context.ChangeTracker.Clear();
        var state = await db.Context.ConversationReadStates.SingleAsync(r => r.UserId == admin.Id);
        Assert.Null(state.LastReadMessageId);
    }

    [Fact]
    public async Task Repoints_chat_links_to_the_target()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");
        Msg(source, 1, "x");
        var link = db.Add(new TelegramChatLink { CompanyId = company.Id, ConversationId = source.Id, ChatId = 1, TelegramUserId = 1, TelegramAccountId = "acct" });

        await merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id);

        db.Context.ChangeTracker.Clear();
        Assert.Equal(target.Id, (await db.Context.TelegramChatLinks.SingleAsync(l => l.Id == link.Id)).ConversationId);
    }

    [Fact]
    public async Task Adopts_the_contact_when_the_target_has_none()
    {
        var target = Conv("1", contactId: null);
        var source = Conv("legacy:1");
        Msg(source, 1, "x");

        await merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id);

        db.Context.ChangeTracker.Clear();
        Assert.Equal(anna.Id, (await db.Context.Conversations.SingleAsync(c => c.Id == target.Id)).ContactId);
    }

    [Fact]
    public async Task Only_owner_and_admin_may_merge()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");

        await Assert.ThrowsAsync<ForbiddenException>(() => merger.MergeAsync(company.Id, agent.Id, Role.ReadOnly, source.Id, target.Id));
    }

    [Fact]
    public async Task Rejects_different_channels_with_a_coded_422()
    {
        var target = Conv("1");
        var source = Conv("2", CommunicationChannel.Whatsapp);

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id));
        Assert.Equal("merge_channel_mismatch", ex.Code);
    }

    [Fact]
    public async Task Rejects_conversations_linked_to_different_contacts()
    {
        var bob = db.Add(new Contact { CompanyId = company.Id, FirstName = "Bob" });
        var target = Conv("1");
        var source = Conv("legacy:1", contactId: bob.Id);

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id));
        Assert.Equal("merge_contact_mismatch", ex.Code);
    }

    [Fact]
    public async Task Another_companys_conversation_and_unknown_ids_are_404_and_self_merge_is_400()
    {
        var target = Conv("1");
        var foreign = Conv("9", companyId: otherCompany.Id, contactId: null);

        await Assert.ThrowsAsync<NotFoundException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, foreign.Id, target.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, target.Id, foreign.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, "nope", target.Id));
        await Assert.ThrowsAsync<BadRequestException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, target.Id, target.Id));
    }

    [Fact]
    public async Task A_provider_message_id_present_in_both_threads_aborts_the_merge_untouched()
    {
        var target = Conv("1");
        var source = Conv("legacy:1");
        Msg(target, 1, "a", providerId: "42");
        Msg(source, 2, "b", providerId: "42");
        Msg(source, 3, "c", providerId: "43");

        await Assert.ThrowsAsync<ConflictException>(() => merger.MergeAsync(company.Id, admin.Id, Role.Admin, source.Id, target.Id));

        Assert.Equal(2, await db.Context.Communications.CountAsync(m => m.ConversationId == source.Id));
        Assert.False((await db.Context.Conversations.SingleAsync(c => c.Id == source.Id)).IsArchived);
    }
}
