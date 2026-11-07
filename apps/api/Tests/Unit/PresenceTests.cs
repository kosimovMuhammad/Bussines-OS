using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// B2: presence of CRM users (SignalR connections + persisted last seen) and the conversation presence endpoint.
public class PresenceTests
{
    [Fact]
    public void Tracker_reports_first_and_last_connection_only()
    {
        var t = new PresenceTracker();

        Assert.True(t.Connected("c", "u", "1"));
        Assert.False(t.Connected("c", "u", "2"));
        Assert.False(t.Disconnected("c", "u", "1"));
        Assert.True(t.IsOnline("c", "u"));
        Assert.True(t.Disconnected("c", "u", "2"));
        Assert.False(t.IsOnline("c", "u"));
        Assert.False(t.Disconnected("c", "u", "2")); // already gone: no second "offline"
    }

    [Fact]
    public void Tracker_lists_online_users_per_company()
    {
        var t = new PresenceTracker();
        t.Connected("c1", "a", "1");
        t.Connected("c1", "b", "2");
        t.Connected("c2", "z", "3");

        Assert.Equal(["a", "b"], t.OnlineUserIds("c1").Order());
        Assert.Equal(["z"], t.OnlineUserIds("c2"));
    }

    [Fact]
    public async Task Users_list_shows_online_flag_and_last_seen_only_while_offline_and_never_other_companies()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "A" });
        var other = db.Add(new Company { Name = "B" });
        var seen = new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        var ann = db.Add(new User { CompanyId = company.Id, Name = "Ann", Email = "a@x.test", LastSeenAt = seen });
        var bob = db.Add(new User { CompanyId = company.Id, Name = "Bob", Email = "b@x.test", LastSeenAt = seen });
        db.Add(new User { CompanyId = other.Id, Name = "Eve", Email = "e@x.test" });
        db.Add(new User { CompanyId = company.Id, Name = "Gone", Email = "g@x.test", Status = UserStatus.Suspended });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var tracker = new PresenceTracker();
        tracker.Connected(company.Id, bob.Id, "x");
        var service = new PresenceService(db.Context, tracker);

        var list = await service.ListUsersAsync(company.Id);

        Assert.Equal(["Ann", "Bob"], list.Select(u => u.Name));
        Assert.Equal(seen, list[0].LastSeenAt);
        Assert.False(list[0].IsOnline);
        Assert.True(list[1].IsOnline);
        Assert.Null(list[1].LastSeenAt);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetUserAsync(company.Id, "missing"));
        Assert.Equal(ann.Id, (await service.GetUserAsync(company.Id, ann.Id)).UserId);
    }

    [Fact]
    public async Task MarkSeen_stores_the_timestamp_for_that_user_only()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "A" });
        var ann = db.Add(new User { CompanyId = company.Id, Name = "Ann", Email = "a@x.test" });
        var bob = db.Add(new User { CompanyId = company.Id, Name = "Bob", Email = "b@x.test" });
        var service = new PresenceService(db.Context, new PresenceTracker());

        var at = await service.MarkSeenAsync(company.Id, ann.Id);

        Assert.Equal(at, db.Context.Users.Single(u => u.Id == ann.Id).LastSeenAt);
        Assert.Null(db.Context.Users.Single(u => u.Id == bob.Id).LastSeenAt);
    }

    [Fact]
    public async Task Conversation_presence_is_unsupported_for_customers_but_reports_the_last_inbound_time()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "A" });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var conv = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "a", ExternalThreadId = "t" });
        var at = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        db.Context.Communications.Add(new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conv.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Inbound, Content = "hi", Timestamp = at });
        db.Context.Communications.Add(new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conv.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Outbound, Content = "yo", Timestamp = at.AddHours(1) });
        db.Context.SaveChanges();
        var service = new PresenceService(db.Context, new PresenceTracker());

        var dto = await service.GetConversationAsync(company.Id, conv.Id);

        Assert.False(dto.Supported);
        Assert.False(dto.IsOnline);
        Assert.Null(dto.LastSeenAt);
        Assert.Equal(at, dto.LastActivityAt);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetConversationAsync(company.Id, "missing"));
    }
}
