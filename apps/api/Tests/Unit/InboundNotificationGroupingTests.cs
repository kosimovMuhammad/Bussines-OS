using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Notifications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Inbound chat messages -> ONE in-app notification per (visible user, conversation) while unread, real-time events,
// read-on-open, preferences. See NotificationService.NotifyInboundMessageAsync.
public class InboundNotificationGroupingTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Admin { get; }
        public User Sales1 { get; }     // branch b1
        public User Sales2 { get; }     // branch b2
        public FakeRealtimeNotifier Realtime { get; } = new();
        public NotificationService Service { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            var b1 = Db.Add(new Branch { CompanyId = Company.Id, Name = "B1" });
            var b2 = Db.Add(new Branch { CompanyId = Company.Id, Name = "B2" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@x.test", Role = Role.Owner });
            Admin = Db.Add(new User { CompanyId = Company.Id, Name = "Admin", Email = "a@x.test", Role = Role.Admin, BranchId = b2.Id });
            Sales1 = Db.Add(new User { CompanyId = Company.Id, Name = "S1", Email = "s1@x.test", Role = Role.Sales, BranchId = b1.Id });
            Sales2 = Db.Add(new User { CompanyId = Company.Id, Name = "S2", Email = "s2@x.test", Role = Role.Sales, BranchId = b2.Id });
            Branch1 = b1;
            Service = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance, Realtime, new FakeFileStorageService());
        }

        public Branch Branch1 { get; }

        public Conversation Conversation(Contact? contact, CommunicationChannel channel = CommunicationChannel.Telegram, string? avatarKey = null)
        {
            var conversation = new Conversation
            {
                CompanyId = Company.Id, Channel = channel, ChannelAccountId = "acct", ExternalThreadId = Guid.NewGuid().ToString("N"),
                ContactId = contact?.Id, ExternalDisplayName = "Nilufar", AvatarStorageKey = avatarKey,
            };
            return Db.Add(conversation);
        }

        public Communication Inbound(Conversation conversation, string text, CommunicationChannel? channel = null)
        {
            var message = new Communication
            {
                CompanyId = Company.Id, ConversationId = conversation.Id, ContactId = conversation.ContactId, Channel = channel ?? conversation.Channel,
                Direction = CommunicationDirection.Inbound, Content = text, Status = CommunicationStatus.Received, Timestamp = DateTime.UtcNow,
            };
            return Db.Add(message);
        }

        public List<Notification> Rows() => Db.Context.Notifications.AsNoTracking().OrderBy(n => n.UserId).ToList();

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task SecondMessageInTheSameChat_UpdatesTheUnreadRow_InsteadOfAddingOne()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });   // no branch: everyone sees it
        var conversation = f.Conversation(contact, avatarKey: "avatars/n.jpg");

        var first = f.Inbound(conversation, "Salom");
        await f.Service.NotifyInboundMessageAsync(first);
        var second = f.Inbound(conversation, "Narxi qancha?");
        await f.Service.NotifyInboundMessageAsync(second);

        var rows = f.Rows();
        Assert.Equal(4, rows.Count);                                    // one per user, not one per message
        Assert.All(rows, r => Assert.Equal((NotificationType.NewMessage, "conversation", conversation.Id, 2, "Narxi qancha?", second.Id, false),
            (r.Type, r.RelatedEntityType, r.RelatedEntityId, r.UnreadCount, r.Body, r.MessageId, r.IsRead)));
        Assert.All(rows, r => Assert.Equal(("Nilufar", CommunicationChannel.Telegram, "avatars/n.jpg"), (r.Title, r.Channel, r.AvatarStorageKey)));

        // Real-time: Created for the first message, Updated for the second, plus the unread counter (1 row, not 2 messages).
        var mine = f.Realtime.UserEvents.Where(e => e.UserId == f.Owner.Id).Select(e => e.Name).ToList();
        Assert.Equal(["NotificationCreated", "UnreadNotificationCountChanged", "NotificationUpdated", "UnreadNotificationCountChanged"], mine);
        var count = Assert.IsType<UnreadNotificationCountDto>(f.Realtime.UserEvents.Last(e => e.UserId == f.Owner.Id).Payload);
        Assert.Equal(1, count.UnreadCount);
        var updated = Assert.IsType<NotificationDto>(f.Realtime.UserEvents.Last(e => e.UserId == f.Owner.Id && e.Name == "NotificationUpdated").Payload);
        Assert.Equal(2, updated.Count);
        Assert.Equal("Narxi qancha?", updated.Body);
    }

    [Fact]
    public async Task Dto_CarriesChannelAvatarCountMessageAndReadyDeepLink()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });
        var conversation = f.Conversation(contact, avatarKey: "avatars/n.jpg");
        var message = f.Inbound(conversation, "Salom");
        await f.Service.NotifyInboundMessageAsync(message);

        var dto = Assert.Single((await f.Service.ListAsync(f.Owner.Id, new QueryNotificationsRequest())).Data);

        Assert.Equal(("NewMessage", "Telegram", "Nilufar", "Salom", "conversation", conversation.Id, message.Id, 1, false),
            (dto.Type, dto.Channel, dto.Title, dto.Body, dto.RelatedEntityType, dto.RelatedEntityId, dto.MessageId, dto.Count, dto.IsRead));
        Assert.Equal($"/communications?channel=telegram&conversation={conversation.Id}&message={message.Id}", dto.DeepLink);
        Assert.False(string.IsNullOrEmpty(dto.AvatarUrl));
        Assert.True(dto.UpdatedAt >= dto.CreatedAt);
    }

    [Fact]
    public async Task EveryChannel_RaisesNotification_EmailUsesTheSubjectAsPreview()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });
        foreach (var channel in new[] { CommunicationChannel.Whatsapp, CommunicationChannel.Instagram, CommunicationChannel.Telegram, CommunicationChannel.Email, CommunicationChannel.Sms })
        {
            var conversation = f.Conversation(contact, channel);
            var message = f.Inbound(conversation, channel == CommunicationChannel.Email ? "Offer\n\nlong body" : "hi");
            if (channel == CommunicationChannel.Email)
            {
                message.Subject = "Offer";
                f.Db.Context.SaveChanges();
            }

            await f.Service.NotifyInboundMessageAsync(message);
        }

        var forOwner = f.Rows().Where(r => r.UserId == f.Owner.Id).ToList();
        Assert.Equal(5, forOwner.Count);                                // five chats -> five rows
        Assert.Equal("Offer", forOwner.Single(r => r.Channel == CommunicationChannel.Email).Body);
        Assert.Equal(5, forOwner.Select(r => r.Channel).Distinct().Count());
    }

    [Fact]
    public async Task Visibility_UnlinkedChat_OnlyOwnerAndAdmin()
    {
        using var f = new Fixture();
        var conversation = f.Conversation(null);

        await f.Service.NotifyInboundMessageAsync(f.Inbound(conversation, "who am i"));

        Assert.Equal(new[] { f.Owner.Id, f.Admin.Id }.OrderBy(x => x), f.Rows().Select(r => r.UserId).OrderBy(x => x));
    }

    [Fact]
    public async Task Visibility_ContactInABranch_OwnerAndThatBranchOnly()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar", BranchId = f.Branch1.Id });
        var conversation = f.Conversation(contact);

        await f.Service.NotifyInboundMessageAsync(f.Inbound(conversation, "salom"));

        Assert.Equal(new[] { f.Owner.Id, f.Sales1.Id }.OrderBy(x => x), f.Rows().Select(r => r.UserId).OrderBy(x => x));
        Assert.DoesNotContain(f.Realtime.UserEvents, e => e.UserId == f.Sales2.Id || e.UserId == f.Admin.Id);
    }

    [Fact]
    public async Task SuspendedUsers_AreNotNotified()
    {
        using var f = new Fixture();
        f.Sales1.Status = UserStatus.Suspended;
        f.Db.Context.SaveChanges();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });

        await f.Service.NotifyInboundMessageAsync(f.Inbound(f.Conversation(contact), "salom"));

        Assert.DoesNotContain(f.Rows(), r => r.UserId == f.Sales1.Id);
    }

    [Fact]
    public async Task InAppPreferenceOff_SkipsThatUserOnly()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });
        await f.Service.UpdatePreferencesAsync(f.Company.Id, f.Sales1.Id, new UpdateNotificationPreferencesRequest(
            [new NotificationPreferenceItem(NotificationType.NewMessage, NotificationChannel.InApp, false)]));

        await f.Service.NotifyInboundMessageAsync(f.Inbound(f.Conversation(contact), "salom"));

        var users = f.Rows().Select(r => r.UserId).ToList();
        Assert.DoesNotContain(f.Sales1.Id, users);
        Assert.Contains(f.Owner.Id, users);
        Assert.DoesNotContain(f.Realtime.UserEvents, e => e.UserId == f.Sales1.Id);
    }

    [Fact]
    public async Task OutboundMessages_DoNotNotify()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });
        var message = f.Inbound(f.Conversation(contact), "reply");
        message.Direction = CommunicationDirection.Outbound;

        await f.Service.NotifyInboundMessageAsync(message);

        Assert.Empty(f.Rows());
    }

    [Fact]
    public async Task OpeningTheConversation_MarksItsNotificationRead_AndTheNextMessageStartsANewRow()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Nilufar" });
        var conversation = f.Conversation(contact);
        await f.Service.NotifyInboundMessageAsync(f.Inbound(conversation, "one"));
        var conversations = new ConversationsService(f.Db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector(), f.Realtime, null, f.Service);
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        f.Realtime.UserEvents.Clear();

        await conversations.MarkReadAsync(f.Company.Id, f.Owner.Id, conversation.Id, new BusinessOS.Application.ViewModels.Communications.MarkConversationReadRequest());

        var mine = f.Rows().Single(r => r.UserId == f.Owner.Id);
        Assert.True(mine.IsRead);
        Assert.NotNull(mine.ReadAt);
        Assert.All(f.Rows().Where(r => r.UserId != f.Owner.Id), r => Assert.False(r.IsRead));      // other people's bells stay
        Assert.Contains(f.Realtime.UserEvents, e => e.UserId == f.Owner.Id && e.Name == "NotificationUpdated" && ((NotificationDto)e.Payload).IsRead);
        var count = Assert.IsType<UnreadNotificationCountDto>(f.Realtime.UserEvents.Last(e => e.UserId == f.Owner.Id && e.Name == "UnreadNotificationCountChanged").Payload);
        Assert.Equal(0, count.UnreadCount);

        await f.Service.NotifyInboundMessageAsync(f.Inbound(conversation, "two"));

        var ownerRows = f.Rows().Where(r => r.UserId == f.Owner.Id).OrderBy(r => r.IsRead ? 0 : 1).ToList();
        Assert.Equal(2, ownerRows.Count);                              // the read one is history, the new one is unread with count 1
        Assert.Equal((false, 1, "two"), (ownerRows[1].IsRead, ownerRows[1].UnreadCount, ownerRows[1].Body));
    }

    [Fact]
    public async Task IncomingCall_ThenAnswered_IsRead_ThenMissedCallBecomesMissedWithDeepLink()
    {
        using var f = new Fixture();

        await f.Service.NotifyIncomingCallAsync(f.Company.Id, f.Sales1.Id, "call-1", "Ann", null, video: false);
        var ringing = Assert.Single(f.Rows());
        Assert.Equal((NotificationType.IncomingCall, "call", "call-1", "Ann", "Incoming call", false), (ringing.Type, ringing.RelatedEntityType, ringing.RelatedEntityId, ringing.Title, ringing.Body, ringing.IsRead));

        await f.Service.NotifyMissedCallAsync(f.Company.Id, f.Sales1.Id, "call-1", "Ann", null, video: true);

        var missed = Assert.Single(f.Rows());                           // same row, now "missed", unread
        Assert.Equal((NotificationType.MissedCall, "Missed video call", false), (missed.Type, missed.Body, missed.IsRead));
        var dto = Assert.IsType<NotificationDto>(f.Realtime.UserEvents.Last(e => e.Name == "NotificationUpdated").Payload);
        Assert.Equal("/calls?call=call-1", dto.DeepLink);

        await f.Service.NotifyIncomingCallAsync(f.Company.Id, f.Sales1.Id, "call-2", "Ann", null, video: false);
        await f.Service.ResolveCallAsync(f.Company.Id, f.Sales1.Id, "call-2");
        Assert.True(f.Rows().Single(r => r.RelatedEntityId == "call-2").IsRead);
    }
}
