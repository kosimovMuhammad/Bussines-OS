using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Message history must never disappear as a side effect of deleting something else.
public class ConversationDeleteBehaviorTests
{
    [Fact]
    public void DeletingConversation_WithMessages_IsRefused_HistoryUntouched()
    {
        using var db = new TestDb();
        var (company, conversation, message) = Seed(db);
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        db.Context.Conversations.Remove(conversation);

        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
        db.Context.ChangeTracker.Clear();
        Assert.NotNull(db.Context.Communications.SingleOrDefault(c => c.Id == message.Id));
        Assert.NotNull(db.Context.Conversations.SingleOrDefault(c => c.Id == conversation.Id));
        Assert.NotNull(company);
    }

    [Fact]
    public void DeletingConversation_WithMessages_IsRefusedAtTheDatabaseToo_NotJustByTheChangeTracker()
    {
        using var db = new TestDb();
        var (_, conversation, message) = Seed(db);
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        // Raw SQL bypasses EF entirely: only the FK can stop this.
        Assert.ThrowsAny<Exception>(() =>
            db.Context.Database.ExecuteSqlRaw("DELETE FROM conversations WHERE id = {0}", conversation.Id));

        Assert.Equal(1, db.Context.Communications.Count(c => c.Id == message.Id));
    }

    [Fact]
    public void DeletingEmptyConversation_IsAllowed()
    {
        using var db = new TestDb();
        var (company, _, _) = Seed(db);
        var empty = new Conversation
        {
            CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "empty",
        };
        db.Context.Conversations.Add(empty);
        db.Context.SaveChanges();
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        db.Context.Conversations.Remove(empty);
        db.Context.SaveChanges();

        Assert.False(db.Context.Conversations.Any(c => c.Id == empty.Id));
    }

    [Fact]
    public void ArchivingConversation_KeepsMessages()
    {
        using var db = new TestDb();
        var (_, conversation, message) = Seed(db);

        conversation.IsArchived = true;
        db.Context.SaveChanges();

        Assert.Equal(1, db.Context.Communications.Count(c => c.Id == message.Id));
    }

    [Fact]
    public void DeletingCompany_StillWorks_RemovesItsConversationsAndMessages()
    {
        // Tenant removal cascades to conversations AND communications in one statement; the
        // conversation->communication FK must not make that order-dependent.
        using var db = new TestDb();
        var (company, _, _) = Seed(db);
        db.Context.ChangeTracker.Clear();
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        db.Context.Database.ExecuteSqlRaw("DELETE FROM companies WHERE id = {0}", company.Id);

        Assert.Empty(db.Context.Conversations);
        Assert.Empty(db.Context.Communications);
    }

    [Fact]
    public void DeletingMessage_CascadesToItsAttachmentsReactionsEditsAndHiddenMarkers()
    {
        using var db = new TestDb();
        var (company, _, message) = Seed(db);
        var user = new User { CompanyId = company.Id, Name = "U", Email = "u@x.test", PasswordHash = "x" };
        db.Context.Users.Add(user);
        db.Context.SaveChanges();
        db.Context.MessageAttachments.Add(new MessageAttachment { CompanyId = company.Id, CommunicationId = message.Id, Type = MessageAttachmentType.File, StorageKey = "k", MimeType = "text/plain" });
        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "x", UserId = user.Id });
        db.Context.CommunicationEdits.Add(new CommunicationEdit { CompanyId = company.Id, CommunicationId = message.Id, PreviousContent = "old" });
        db.Context.MessageHiddenForUsers.Add(new MessageHiddenForUser { CompanyId = company.Id, CommunicationId = message.Id, UserId = user.Id });
        db.Context.SaveChanges();
        db.Context.ChangeTracker.Clear();
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        db.Context.Database.ExecuteSqlRaw("DELETE FROM communications WHERE id = {0}", message.Id);

        Assert.Empty(db.Context.MessageAttachments);
        Assert.Empty(db.Context.MessageReactions);
        Assert.Empty(db.Context.CommunicationEdits);
        Assert.Empty(db.Context.MessageHiddenForUsers);
    }

    private static (Company Company, Conversation Conversation, Communication Message) Seed(TestDb db)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        db.Context.SaveChanges();
        var conversation = new Conversation
        {
            CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "t",
        };
        db.Context.Conversations.Add(conversation);
        db.Context.SaveChanges();
        var message = new Communication
        {
            CompanyId = company.Id, ConversationId = conversation.Id, Channel = CommunicationChannel.Telegram,
            Direction = CommunicationDirection.Inbound, Content = "hello", ProviderMessageId = "1",
        };
        db.Context.Communications.Add(message);
        db.Context.SaveChanges();
        return (company, conversation, message);
    }
}
