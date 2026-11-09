using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// B1: conversation list / history / read state. Runs against the real DataContext (SQLite), so the global
// query filters (company, contact-branch, unlinked = Owner/Admin only) are what is exercised.
public class ConversationsReadTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Me { get; }
        public User Other { get; }
        public Contact Anna { get; }
        public ConversationsService Service { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Me = Db.Add(new User { CompanyId = Company.Id, Name = "Me", Email = "me@x.test", Role = Role.Owner });
            Other = Db.Add(new User { CompanyId = Company.Id, Name = "Other", Email = "o@x.test", Role = Role.Sales });
            Anna = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Anna", LastName = "K" });
            Service = new ConversationsService(Db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector());
            Db.TenantContext.Set(Company.Id, Role.Owner, null);
        }

        public Conversation Conv(string thread, CommunicationChannel channel = CommunicationChannel.Telegram, bool linked = true)
        {
            var c = new Conversation
            {
                CompanyId = Company.Id, Channel = channel, ChannelAccountId = "acct", ExternalThreadId = thread,
                ContactId = linked ? Anna.Id : null,
            };
            return Db.Add(c);
        }

        public Communication Msg(Conversation c, string text, int minute, CommunicationDirection dir = CommunicationDirection.Inbound)
        {
            var m = new Communication
            {
                CompanyId = Company.Id, ContactId = c.ContactId, ConversationId = c.Id, Channel = c.Channel, Direction = dir, Content = text,
                Timestamp = new DateTime(2026, 1, 1, 10, minute, 0, DateTimeKind.Utc),
                Status = dir == CommunicationDirection.Inbound ? CommunicationStatus.Received : CommunicationStatus.Sent,
            };
            Db.Context.Communications.Add(m);
            c.LastMessageId = m.Id;
            c.LastMessageAt = m.Timestamp;
            c.LastMessagePreview = text;
            Db.Context.SaveChanges();
            return m;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task List_IsNewestFirst_CarriesUnreadCountAndLastMessageInfo_AndPagesWithACursor()
    {
        using var f = new Fixture();
        var a = f.Conv("a"); var b = f.Conv("b"); var c = f.Conv("c");
        f.Msg(a, "a1", 1); f.Msg(b, "b1", 5); f.Msg(b, "b2", 6, CommunicationDirection.Outbound); f.Msg(c, "c1", 9); f.Msg(c, "c2", 10);

        var page1 = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(Limit: 2));
        var page2 = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(Limit: 2, Cursor: page1.NextCursor));

        Assert.Equal(["c2", "b2"], page1.Items.Select(i => i.LastMessagePreview));
        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextCursor);
        Assert.Equal(2, page1.Items[0].UnreadCount);
        Assert.Equal(1, page1.Items[1].UnreadCount); // b2 is outbound
        Assert.Equal("Outbound", page1.Items[1].LastMessageDirection);
        Assert.Equal("Anna K", page1.Items[0].DisplayName);
        Assert.Equal(new DateTime(2026, 1, 1, 10, 5, 0, DateTimeKind.Utc), page1.Items[1].LastInboundAt);
        var last = Assert.Single(page2.Items);
        Assert.Equal("a1", last.LastMessagePreview);
        Assert.False(page2.HasMore);
        Assert.Null(page2.NextCursor);
    }

    [Fact]
    public async Task MarkRead_ZeroesUnreadForThatUserOnly_AndNeverMovesBackwards()
    {
        using var f = new Fixture();
        var conv = f.Conv("a");
        var m1 = f.Msg(conv, "1", 1); var m2 = f.Msg(conv, "2", 2); var m3 = f.Msg(conv, "3", 3);

        var afterSecond = await f.Service.MarkReadAsync(f.Company.Id, f.Me.Id, conv.Id, new MarkConversationReadRequest(m2.Id));
        var older = await f.Service.MarkReadAsync(f.Company.Id, f.Me.Id, conv.Id, new MarkConversationReadRequest(m1.Id));
        var otherUser = await f.Service.GetAsync(f.Company.Id, f.Other.Id, conv.Id);
        var all = await f.Service.MarkReadAsync(f.Company.Id, f.Me.Id, conv.Id, new MarkConversationReadRequest());

        Assert.Equal(1, afterSecond.UnreadCount);
        Assert.Equal(m2.Id, older.LastReadMessageId);   // marking an older message did not re-open m2
        Assert.Equal(1, older.UnreadCount);
        Assert.Equal(3, otherUser.UnreadCount);          // read state is per user
        Assert.Equal(0, all.UnreadCount);
        Assert.Equal(m3.Id, all.LastReadMessageId);
    }

    [Fact]
    public async Task Filters_Channel_Unread_Archived_Linked_Search_Assignee()
    {
        using var f = new Fixture();
        var tg = f.Conv("tg"); var ig = f.Conv("ig", CommunicationChannel.Instagram);
        var unlinked = f.Conv("u", linked: false);
        var archived = f.Conv("old"); archived.IsArchived = true; f.Db.Context.SaveChanges();
        f.Msg(tg, "hello world", 1); f.Msg(ig, "price?", 2); f.Msg(unlinked, "who", 3); f.Msg(archived, "x", 4);
        await f.Service.MarkReadAsync(f.Company.Id, f.Me.Id, ig.Id, new MarkConversationReadRequest());
        await f.Service.UpdateAsync(f.Company.Id, f.Me.Id, tg.Id, new UpdateConversationRequest(AssignedUserId: f.Other.Id));

        async Task<string[]> Ids(QueryConversationsRequest q) => (await f.Service.ListAsync(f.Company.Id, f.Me.Id, q)).Items.Select(i => i.Id).OrderBy(x => x).ToArray();

        Assert.Equal([ig.Id], await Ids(new(Channel: CommunicationChannel.Instagram)));
        Assert.Equal(new[] { tg.Id, unlinked.Id }.OrderBy(x => x), await Ids(new(UnreadOnly: true)));
        Assert.Equal([archived.Id], await Ids(new(Archived: true)));
        Assert.Equal([unlinked.Id], await Ids(new(Linked: false)));
        Assert.Equal(new[] { tg.Id, ig.Id }.OrderBy(x => x), await Ids(new(Linked: true)));
        Assert.Equal([tg.Id], await Ids(new(Search: "HELLO")));
        Assert.Equal([tg.Id], await Ids(new(AssignedTo: f.Other.Id)));
        Assert.Equal(new[] { ig.Id, unlinked.Id }.OrderBy(x => x), await Ids(new(AssignedTo: "none")));
    }

    [Fact]
    public async Task UnreadCounts_PerChannel_ExcludeArchived_AndOutbound()
    {
        using var f = new Fixture();
        var tg = f.Conv("tg"); var ig = f.Conv("ig", CommunicationChannel.Instagram); var old = f.Conv("old"); old.IsArchived = true;
        f.Msg(tg, "1", 1); f.Msg(tg, "2", 2); f.Msg(tg, "out", 3, CommunicationDirection.Outbound); f.Msg(ig, "3", 4); f.Msg(old, "4", 5);

        var counts = await f.Service.GetUnreadCountsAsync(f.Company.Id, f.Me.Id);

        Assert.Equal(3, counts.Total);
        Assert.Equal(2, counts.TotalConversations);
        Assert.Equal(2, counts.Channels.Single(c => c.Channel == "Telegram").UnreadCount);
        Assert.Equal(1, counts.Channels.Single(c => c.Channel == "Instagram").UnreadConversations);
    }

    [Fact]
    public async Task Messages_PageBackwardsWithBefore_OldestFirst_WithReplyPreviewReactionsAttachmentsAndPlaceholders()
    {
        using var f = new Fixture();
        var conv = f.Conv("a");
        var m1 = f.Msg(conv, "first", 1);
        var m2 = f.Msg(conv, "second", 2, CommunicationDirection.Outbound);
        var m3 = f.Msg(conv, "third", 3);
        m3.ReplyToCommunicationId = m1.Id;
        m2.EditedAt = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
        m2.SenderUserId = f.Me.Id;
        var m4 = f.Msg(conv, "secret", 4);
        m4.DeletedAt = DateTime.UtcNow;
        m4.DeletedScope = DeletedScope.Everyone;
        f.Db.Add(new MessageReaction { CompanyId = f.Company.Id, CommunicationId = m1.Id, UserId = f.Me.Id, Emoji = "👍" });
        f.Db.Add(new MessageReaction { CompanyId = f.Company.Id, CommunicationId = m1.Id, ExternalSenderId = "cust", Emoji = "👍" });
        f.Db.Add(new MessageAttachment { CompanyId = f.Company.Id, CommunicationId = m1.Id, Type = MessageAttachmentType.Image, StorageKey = "k/1.png", MimeType = "image/png", SizeBytes = 5 });
        f.Db.Context.SaveChanges();

        var newest = await f.Service.ListMessagesAsync(f.Company.Id, f.Me.Id, conv.Id, null, 2);
        var older = await f.Service.ListMessagesAsync(f.Company.Id, f.Me.Id, conv.Id, newest.NextBefore, 10);

        Assert.Equal(["third", ""], newest.Items.Select(m => m.Content));
        Assert.True(newest.HasMore);
        Assert.Equal(m3.Id, newest.NextBefore);
        Assert.Equal(["first", "second"], older.Items.Select(m => m.Content));
        Assert.False(older.HasMore);
        var deleted = newest.Items[1];
        Assert.True(deleted.IsDeleted);
        Assert.Empty(deleted.Attachments);
        var reply = newest.Items[0].ReplyTo!;
        Assert.Equal((m1.Id, "Anna K", "first"), (reply.Id, reply.SenderName, reply.Preview));
        var first = older.Items[0];
        var reaction = Assert.Single(first.Reactions);
        Assert.Equal((2, true), (reaction.Count, reaction.ReactedByMe));
        Assert.Equal("https://fake-storage.test/download/k/1.png", Assert.Single(first.Attachments).Url);
        Assert.True(older.Items[1].IsEdited);
        Assert.Equal("Me", older.Items[1].SenderName);
    }

    [Fact]
    public async Task MessagesDeletedForMe_AreHiddenOnlyFromThatUser()
    {
        using var f = new Fixture();
        var conv = f.Conv("a");
        var keep = f.Msg(conv, "keep", 1);
        var hide = f.Msg(conv, "hide", 2);
        f.Db.Add(new MessageHiddenForUser { CompanyId = f.Company.Id, CommunicationId = hide.Id, UserId = f.Me.Id });

        var mine = await f.Service.ListMessagesAsync(f.Company.Id, f.Me.Id, conv.Id, null, 50);
        var theirs = await f.Service.ListMessagesAsync(f.Company.Id, f.Other.Id, conv.Id, null, 50);

        Assert.Equal([keep.Id], mine.Items.Select(m => m.Id));
        Assert.Equal(2, theirs.Items.Count);
        Assert.Equal(1, (await f.Service.GetAsync(f.Company.Id, f.Me.Id, conv.Id)).UnreadCount);
    }

    [Fact]
    public async Task Visibility_UnlinkedChatsAreOwnerAdminOnly_AndOtherCompaniesAreInvisible()
    {
        using var f = new Fixture();
        var unlinked = f.Conv("u", linked: false);
        f.Msg(unlinked, "who is this", 1);
        var foreign = f.Db.Add(new Company { Name = "Other Co" });
        var foreignConv = f.Db.Add(new Conversation { CompanyId = foreign.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "x", ExternalThreadId = "x" });

        f.Db.TenantContext.Set(f.Company.Id, Role.Sales, null);
        var asSales = await f.Service.ListAsync(f.Company.Id, f.Other.Id, new QueryConversationsRequest());
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.GetAsync(f.Company.Id, f.Other.Id, unlinked.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.ListMessagesAsync(f.Company.Id, f.Other.Id, unlinked.Id, null, 10));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.MarkReadAsync(f.Company.Id, f.Other.Id, unlinked.Id, new MarkConversationReadRequest()));
        Assert.Equal(0, (await f.Service.GetUnreadCountsAsync(f.Company.Id, f.Other.Id)).Total);
        // A foreign id with the caller's company is not found either (explicit CompanyId predicate).
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.GetAsync(f.Company.Id, f.Me.Id, foreignConv.Id));

        f.Db.TenantContext.Set(f.Company.Id, Role.Admin, null);
        var asAdmin = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest());

        Assert.Empty(asSales.Items);
        Assert.Single(asAdmin.Items);
        Assert.False(asAdmin.Items[0].IsLinked);
    }

    [Fact]
    public async Task WhatsAppWindow_IsLastInboundPlus24h_AndOtherChannelsHaveNone()
    {
        using var f = new Fixture();
        var wa = f.Conv("wa", CommunicationChannel.Whatsapp);
        var tg = f.Conv("tg");
        var inbound = f.Msg(wa, "hi", 1);
        f.Msg(wa, "reply", 2, CommunicationDirection.Outbound);
        f.Msg(tg, "x", 3);

        var page = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest());

        Assert.Equal(inbound.Timestamp.AddHours(24), page.Items.Single(i => i.Id == wa.Id).WindowExpiresAt);
        Assert.Null(page.Items.Single(i => i.Id == tg.Id).WindowExpiresAt);
    }

    [Fact]
    public async Task Update_ArchivesAndAssigns_ValidatingTheAssigneeBelongsToTheCompany()
    {
        using var f = new Fixture();
        var conv = f.Conv("a");
        var stranger = f.Db.Add(new User { CompanyId = f.Db.Add(new Company { Name = "Z" }).Id, Name = "S", Email = "s@x.test" });

        var archived = await f.Service.UpdateAsync(f.Company.Id, f.Me.Id, conv.Id, new UpdateConversationRequest(IsArchived: true, AssignedUserId: f.Other.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.UpdateAsync(f.Company.Id, f.Me.Id, conv.Id, new UpdateConversationRequest(AssignedUserId: stranger.Id)));
        var cleared = await f.Service.UpdateAsync(f.Company.Id, f.Me.Id, conv.Id, new UpdateConversationRequest(ClearAssignee: true));

        Assert.True(archived.IsArchived);
        Assert.Equal("Other", archived.AssignedUserName);
        Assert.Null(cleared.AssignedUserId);
    }

    [Fact]
    public async Task BadCursorOrBeforeId_Is400()
    {
        using var f = new Fixture();
        var conv = f.Conv("a");
        await Assert.ThrowsAsync<BadRequestException>(() => f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(Cursor: "%%%")));
        await Assert.ThrowsAsync<BadRequestException>(() => f.Service.ListMessagesAsync(f.Company.Id, f.Me.Id, conv.Id, "nope", 10));
    }

    [Fact]
    public async Task List_CanBeNarrowedToOneContact_AcrossChannels_AndPagesStayWithinIt()
    {
        using var f = new Fixture();
        var bob = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Bob" });
        var annaTelegram = f.Conv("a-tg");
        var annaWhatsApp = f.Conv("a-wa", CommunicationChannel.Whatsapp);
        var bobChat = f.Db.Add(new Conversation { CompanyId = f.Company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "acct", ExternalThreadId = "b-tg", ContactId = bob.Id });
        f.Conv("unlinked", linked: false);
        f.Msg(annaTelegram, "hi", 1);
        f.Msg(annaWhatsApp, "salom", 2);
        f.Msg(bobChat, "yo", 3);

        var annas = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(ContactId: f.Anna.Id));
        var bobs = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(ContactId: bob.Id));
        var everything = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest());
        var nobody = await f.Service.ListAsync(f.Company.Id, f.Me.Id, new QueryConversationsRequest(ContactId: "no-such-contact"));

        Assert.Equal(new[] { annaTelegram.Id, annaWhatsApp.Id }.Order(), annas.Items.Select(i => i.Id).Order());
        Assert.Equal(bobChat.Id, Assert.Single(bobs.Items).Id);
        Assert.Equal(4, everything.Items.Count);
        Assert.Empty(nobody.Items);
    }
}
