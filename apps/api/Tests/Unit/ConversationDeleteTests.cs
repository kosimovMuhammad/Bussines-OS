using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Deleting chats from the inbox (one or many): the chat and its messages leave the CRM for everyone,
// the contact stays, and the customer's next message opens a fresh chat.
public class ConversationDeleteTests
{
    private sealed class RecordingEvents : IChatEventPublisher
    {
        public List<string> Deleted { get; } = [];
        public Task MessageAsync(string name, string companyId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReactionsAsync(string companyId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ConversationAsync(string name, string companyId, string conversationId, object payload, CancellationToken cancellationToken = default, string? previousAssigneeId = null) => Task.CompletedTask;
        public Task ProfileUpdatedAsync(string companyId, string conversationId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ConversationDeletedAsync(Conversation conversation, Contact? contact, CancellationToken cancellationToken = default)
        {
            Deleted.Add(conversation.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Sam { get; }
        public Contact Anna { get; }
        public FakeFileStorageService Storage { get; } = new();
        public RecordingEvents Events { get; } = new();
        public ConversationsService Service { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
            Sam = Db.Add(new User { CompanyId = Company.Id, Name = "Sam", Email = "s@x.test", Role = Role.Sales });
            Anna = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Anna" });
            Service = new ConversationsService(Db.Context, Storage, new SqliteUniqueViolationDetector(), events: Events, auditLog: new AuditLogService(Db.Context));
            As(Role.Owner, Owner.Id);
        }

        public void As(Role role, string userId) => Db.TenantContext.Set(Company.Id, role, null, userId);

        public Conversation Chat(string thread, string? assignee = null, string? avatarKey = null)
        {
            var c = Db.Add(new Conversation
            {
                CompanyId = Company.Id, ContactId = Anna.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "bot",
                ExternalThreadId = thread, AssignedUserId = assignee, AvatarStorageKey = avatarKey,
            });
            var m = Db.Add(new Communication
            {
                CompanyId = Company.Id, ContactId = Anna.Id, ConversationId = c.Id, Channel = CommunicationChannel.Telegram,
                Direction = CommunicationDirection.Inbound, Content = "hi " + thread, Timestamp = DateTime.UtcNow,
            });
            Db.Add(new MessageAttachment { CompanyId = Company.Id, CommunicationId = m.Id, Type = MessageAttachmentType.Image, StorageKey = $"files/{thread}.jpg", MimeType = "image/jpeg" });
            Db.Add(new Notification { CompanyId = Company.Id, UserId = Owner.Id, Type = NotificationType.NewMessage, Title = "New message", Body = "hi", RelatedEntityType = "conversation", RelatedEntityId = c.Id });
            Db.Context.ChangeTracker.Clear();
            return c;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Delete_RemovesTheChatItsMessagesFilesAndBellEntries_KeepsTheContactAndOtherChats()
    {
        using var f = new Fixture();
        var gone = f.Chat("gone", avatarKey: "avatars/gone.jpg");
        var kept = f.Chat("kept");
        var link = f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, ContactId = f.Anna.Id, ConversationId = gone.Id, ChatId = 42 });

        await f.Service.DeleteAsync(f.Company.Id, f.Owner.Id, gone.Id);

        f.Db.Context.ChangeTracker.Clear();
        var ctx = f.Db.Context;
        Assert.False(ctx.Conversations.IgnoreQueryFilters().Any(c => c.Id == gone.Id));
        Assert.False(ctx.Communications.IgnoreQueryFilters().Any(m => m.ConversationId == gone.Id));
        Assert.Single(ctx.MessageAttachments.IgnoreQueryFilters()); // only the kept chat's file
        Assert.False(ctx.Notifications.IgnoreQueryFilters().Any(n => n.RelatedEntityId == gone.Id));
        Assert.True(ctx.Conversations.IgnoreQueryFilters().Any(c => c.Id == kept.Id));
        Assert.True(ctx.Contacts.IgnoreQueryFilters().Any(c => c.Id == f.Anna.Id));
        Assert.Null(ctx.TelegramChatLinks.IgnoreQueryFilters().Single(l => l.Id == link.Id).ConversationId); // link kept, detached
        Assert.Equal(["avatars/gone.jpg", "files/gone.jpg"], f.Storage.Deleted.OrderBy(k => k));
        Assert.Equal([gone.Id], f.Events.Deleted);
        Assert.True(ctx.AuditLogs.IgnoreQueryFilters().Any(a => a.Action == "conversation.deleted" && a.TargetId == gone.Id));
    }

    [Fact]
    public async Task AnAgent_CannotDeleteAColleaguesChat_ItAnswersNotFound()
    {
        using var f = new Fixture();
        var bonas = f.Chat("bona", assignee: f.Owner.Id);
        f.As(Role.Sales, f.Sam.Id);

        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.DeleteAsync(f.Company.Id, f.Sam.Id, bonas.Id));

        f.Db.Context.ChangeTracker.Clear();
        Assert.True(f.Db.Context.Communications.IgnoreQueryFilters().Any(m => m.ConversationId == bonas.Id));
    }

    [Fact]
    public async Task BulkDelete_DeletesEveryVisibleChat_AndReportsTheRest()
    {
        using var f = new Fixture();
        var a = f.Chat("a");
        var b = f.Chat("b");
        var c = f.Chat("c");

        var result = await f.Service.BulkDeleteAsync(f.Company.Id, f.Owner.Id, [a.Id, b.Id, "missing", a.Id]);

        Assert.Equal(2, result.Deleted);
        Assert.Equal(["missing"], result.Failed);
        f.Db.Context.ChangeTracker.Clear();
        Assert.Equal([c.Id], f.Db.Context.Conversations.IgnoreQueryFilters().Select(x => x.Id).ToList());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(101, false)]
    [InlineData(3, true)]
    public void BulkDelete_AcceptsOneToAHundredIds(int count, bool valid)
    {
        var ids = Enumerable.Range(0, count).Select(i => $"id-{i}").ToList();
        Assert.Equal(valid, new BulkDeleteConversationsRequestValidator().Validate(new BulkDeleteConversationsRequest(ids)).IsValid);
    }
}
