using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// B3 / B4: search inside one conversation and jumping to an old message (?around=, ?after=).
public class MessageSearchAndAroundTests : IDisposable
{
    private readonly TestDb db = new();
    private readonly Company company;
    private readonly Company other;
    private readonly User me;
    private readonly Contact anna;
    private readonly Conversation conv;
    private readonly ConversationsService service;
    private readonly List<Communication> msgs = [];

    public MessageSearchAndAroundTests()
    {
        company = db.Add(new Company { Name = "Acme" });
        other = db.Add(new Company { Name = "Other" });
        me = db.Add(new User { CompanyId = company.Id, Name = "Me", Email = "me@x.test", Role = Role.Owner });
        anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        service = new ConversationsService(db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector());
        conv = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "t", ContactId = anna.Id });
        for (var i = 1; i <= 20; i++)
        {
            msgs.Add(Msg(conv, i % 5 == 0 ? $"Invoice number {i}" : $"hello {i}", i));
        }
    }

    public void Dispose() => db.Dispose();

    private Communication Msg(Conversation c, string text, int minute)
    {
        var m = new Communication
        {
            CompanyId = c.CompanyId, ContactId = c.ContactId ?? anna.Id, ConversationId = c.Id, Channel = c.Channel,
            Direction = CommunicationDirection.Inbound, Content = text, Status = CommunicationStatus.Received,
            Timestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc).AddMinutes(minute),
        };
        db.Context.Communications.Add(m);
        db.Context.SaveChanges();
        return m;
    }

    [Fact]
    public async Task Search_finds_matches_case_insensitively_newest_first_and_pages()
    {
        var p1 = await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "INVOICE", null, 2);
        var p2 = await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "invoice", p1.NextCursor, 2);

        Assert.Equal(["Invoice number 20", "Invoice number 15"], p1.Items.Select(i => i.Content));
        Assert.True(p1.HasMore);
        Assert.Equal(["Invoice number 10", "Invoice number 5"], p2.Items.Select(i => i.Content));
        Assert.False(p2.HasMore);
        Assert.Null(p2.NextCursor);
        Assert.All(p1.Items, i =>
        {
            Assert.Equal(conv.Id, i.ConversationId);
            Assert.Equal(i.Id, i.JumpTo);
            Assert.Equal("Anna", i.SenderName);
        });
    }

    [Fact]
    public async Task Search_treats_wildcards_literally_and_skips_deleted_messages()
    {
        msgs[4].DeletedAt = DateTime.UtcNow; // "Invoice number 5"
        Msg(conv, "100% sure", 30);

        Assert.Equal(3, (await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "invoice", null, 50)).Items.Count);
        Assert.Single((await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "100%", null, 50)).Items);
        Assert.Single((await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "%", null, 50)).Items);
    }

    [Fact]
    public async Task Search_requires_a_query_and_stays_inside_the_conversation_and_company()
    {
        var sibling = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "t2", ContactId = anna.Id });
        Msg(sibling, "Invoice elsewhere", 40);
        var foreign = db.Add(new Conversation { CompanyId = other.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "x" });

        await Assert.ThrowsAsync<BadRequestException>(() => service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "  ", null, 10));
        await Assert.ThrowsAsync<NotFoundException>(() => service.SearchMessagesAsync(company.Id, me.Id, foreign.Id, "invoice", null, 10));
        Assert.DoesNotContain((await service.SearchMessagesAsync(company.Id, me.Id, conv.Id, "invoice", null, 50)).Items, i => i.Content == "Invoice elsewhere");
    }

    [Fact]
    public async Task Around_returns_a_window_centred_on_the_message_with_cursors_both_ways()
    {
        var page = await service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 6, around: msgs[9].Id); // minute 10

        Assert.Equal(["hello 7", "hello 8", "hello 9", "Invoice number 10", "hello 11", "hello 12"], page.Items.Select(i => i.Content));
        Assert.True(page.HasMore);
        Assert.Equal(page.Items[0].Id, page.NextBefore);
        Assert.True(page.HasNewer);
        Assert.Equal(page.Items[^1].Id, page.NextAfter);
    }

    [Fact]
    public async Task Around_near_the_start_and_end_reports_no_more_in_that_direction()
    {
        var first = await service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 6, around: msgs[0].Id);
        var last = await service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 6, around: msgs[19].Id);

        Assert.False(first.HasMore);
        Assert.Null(first.NextBefore);
        Assert.True(first.HasNewer);
        Assert.Equal("hello 1", first.Items[0].Content);
        Assert.False(last.HasNewer);
        Assert.Null(last.NextAfter);
        Assert.True(last.HasMore);
        Assert.Equal("Invoice number 20", last.Items[^1].Content);
    }

    [Fact]
    public async Task After_pages_forward_oldest_first_and_before_still_works()
    {
        var page = await service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 3, after: msgs[16].Id); // after minute 17
        var older = await service.ListMessagesAsync(company.Id, me.Id, conv.Id, msgs[3].Id, 10);

        Assert.Equal(["hello 18", "hello 19", "Invoice number 20"], page.Items.Select(i => i.Content));
        Assert.False(page.HasNewer);
        Assert.Equal(["hello 1", "hello 2", "hello 3"], older.Items.Select(i => i.Content));
        Assert.False(older.HasMore);
    }

    [Fact]
    public async Task Around_rejects_unknown_hidden_foreign_messages_and_mixed_cursors()
    {
        var hidden = msgs[2];
        db.Context.MessageHiddenForUsers.Add(new MessageHiddenForUser { CommunicationId = hidden.Id, UserId = me.Id, CompanyId = company.Id });
        db.Context.SaveChanges();
        var sibling = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "t2", ContactId = anna.Id });
        var inSibling = Msg(sibling, "elsewhere", 50);

        await Assert.ThrowsAsync<NotFoundException>(() => service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 10, around: "nope"));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 10, around: hidden.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ListMessagesAsync(company.Id, me.Id, conv.Id, null, 10, around: inSibling.Id));
        await Assert.ThrowsAsync<BadRequestException>(() => service.ListMessagesAsync(company.Id, me.Id, conv.Id, msgs[5].Id, 10, around: msgs[6].Id));
    }
}
