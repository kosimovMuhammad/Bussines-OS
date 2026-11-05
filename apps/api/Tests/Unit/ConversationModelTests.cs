using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Schema-level guarantees of the conversation/message model (SQLite honours the same filtered
// unique indexes and check constraints the Postgres migration creates).
public class ConversationModelTests
{
    [Fact]
    public void CommunicationEnums_AppendOnly_ExistingValuesNotRenumbered()
    {
        Assert.Equal(0, (int)CommunicationStatus.Received);
        Assert.Equal(1, (int)CommunicationStatus.Sent);
        Assert.Equal(2, (int)CommunicationStatus.Failed);
        Assert.Equal(3, (int)CommunicationStatus.Queued);
        Assert.Equal(4, (int)CommunicationStatus.Delivered);
        Assert.Equal(5, (int)CommunicationStatus.Read);
        Assert.Equal(5, (int)CommunicationChannel.Instagram);
        Assert.Equal(6, (int)CommunicationChannel.Sms);
    }

    [Fact]
    public void SameProviderMessageId_InDifferentConversations_IsAllowed()
    {
        // Telegram message ids are only unique per chat.
        using var db = new TestDb();
        var company = SeedCompany(db);
        var a = SeedConversation(db, company.Id, "chat-1");
        var b = SeedConversation(db, company.Id, "chat-2");

        db.Context.Communications.AddRange(Message(company.Id, a.Id, "42"), Message(company.Id, b.Id, "42"));
        db.Context.SaveChanges();

        Assert.Equal(2, db.Context.Communications.Count());
    }

    [Fact]
    public void SameProviderMessageId_InSameConversation_IsRejected()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var conversation = SeedConversation(db, company.Id, "chat-1");
        db.Context.Communications.Add(Message(company.Id, conversation.Id, "42"));
        db.Context.SaveChanges();

        db.Context.Communications.Add(Message(company.Id, conversation.Id, "42"));
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
    }

    [Fact]
    public void NullProviderMessageIds_NeverConflict()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var conversation = SeedConversation(db, company.Id, "chat-1");

        db.Context.Communications.AddRange(Message(company.Id, conversation.Id, null), Message(company.Id, conversation.Id, null));
        db.Context.SaveChanges();

        Assert.Equal(2, db.Context.Communications.Count());
    }

    [Fact]
    public void Conversation_IsUniquePerCompanyChannelAccountThread()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var other = SeedCompany(db);
        SeedConversation(db, company.Id, "chat-1");

        // Same thread id in another company is fine.
        SeedConversation(db, other.Id, "chat-1");

        db.Context.Conversations.Add(new Conversation
        {
            CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "acct", ExternalThreadId = "chat-1",
        });
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
    }

    [Fact]
    public void Reaction_RequiresExactlyOneReactor_AndIsUniquePerReactorAndEmoji()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var user = SeedUser(db, company.Id);
        var message = Message(company.Id, SeedConversation(db, company.Id, "c").Id, "1");
        db.Context.Communications.Add(message);
        db.Context.SaveChanges();

        // Neither reactor set -> check constraint.
        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍" });
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
        db.Context.ChangeTracker.Clear();

        // Both set -> check constraint.
        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍", UserId = user.Id, ExternalSenderId = "x" });
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
        db.Context.ChangeTracker.Clear();

        // One CRM user and one customer may both react with the same emoji; a duplicate may not.
        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍", UserId = user.Id });
        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍", ExternalSenderId = "cust-1" });
        db.Context.SaveChanges();

        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍", UserId = user.Id });
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
        db.Context.ChangeTracker.Clear();

        db.Context.MessageReactions.Add(new MessageReaction { CompanyId = company.Id, CommunicationId = message.Id, Emoji = "👍", ExternalSenderId = "cust-1" });
        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
    }

    [Fact]
    public void DeletingContact_UnlinksConversation_ButKeepsIt()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var contact = new Contact { CompanyId = company.Id, FirstName = "A" };
        db.Context.Contacts.Add(contact);
        db.Context.SaveChanges();
        var conversation = SeedConversation(db, company.Id, "c", contact.Id);
        db.Context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");

        db.Context.Contacts.Remove(contact);
        db.Context.SaveChanges();
        db.Context.ChangeTracker.Clear();

        var reloaded = db.Context.Conversations.Single(c => c.Id == conversation.Id);
        Assert.Null(reloaded.ContactId);
    }

    // ---- visibility: unlinked conversations are company-level, Owner/Admin only ----

    [Theory]
    [InlineData(Role.Owner, null, true)]
    [InlineData(Role.Admin, "branch-1", true)]
    [InlineData(Role.Manager, "branch-1", false)]
    [InlineData(Role.Sales, null, false)]
    [InlineData(Role.Support, "branch-1", false)]
    public void UnlinkedConversation_VisibleOnlyToOwnerAndAdmin(Role role, string? branchId, bool visible)
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var conversation = SeedConversation(db, company.Id, "unlinked-chat");

        db.TenantContext.Set(company.Id, role, branchId);

        Assert.Equal(visible, db.Context.Conversations.Any(c => c.Id == conversation.Id));
    }

    [Fact]
    public void LinkedConversation_FollowsContactBranchScoping()
    {
        using var db = new TestDb();
        var company = SeedCompany(db);
        var branchA = new Branch { CompanyId = company.Id, Name = "A" };
        var branchB = new Branch { CompanyId = company.Id, Name = "B" };
        db.Context.Branches.AddRange(branchA, branchB);
        db.Context.SaveChanges();
        var contact = new Contact { CompanyId = company.Id, FirstName = "X", BranchId = branchA.Id };
        var unassigned = new Contact { CompanyId = company.Id, FirstName = "Y" };
        db.Context.Contacts.AddRange(contact, unassigned);
        db.Context.SaveChanges();
        var inA = SeedConversation(db, company.Id, "a", contact.Id);
        var open = SeedConversation(db, company.Id, "open", unassigned.Id);

        db.TenantContext.Set(company.Id, Role.Manager, branchA.Id);
        Assert.Equal(2, db.Context.Conversations.Count());

        db.TenantContext.Set(company.Id, Role.Manager, branchB.Id);
        Assert.Equal(open.Id, Assert.Single(db.Context.Conversations).Id);

        db.TenantContext.Set(company.Id, Role.Owner, null);
        Assert.Equal(2, db.Context.Conversations.Count());
        Assert.NotNull(inA);
    }

    [Fact]
    public void Conversations_AreTenantIsolated()
    {
        using var db = new TestDb();
        var mine = SeedCompany(db);
        var theirs = SeedCompany(db);
        SeedConversation(db, mine.Id, "m");
        SeedConversation(db, theirs.Id, "t");

        db.TenantContext.Set(mine.Id, Role.Owner, null);

        Assert.Equal(mine.Id, Assert.Single(db.Context.Conversations).CompanyId);
    }

    private static Company SeedCompany(TestDb db)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        db.Context.SaveChanges();
        return company;
    }

    private static User SeedUser(TestDb db, string companyId)
    {
        var user = new User { CompanyId = companyId, Name = "U", Email = $"{Guid.NewGuid():N}@x.test", PasswordHash = "x" };
        db.Context.Users.Add(user);
        db.Context.SaveChanges();
        return user;
    }

    private static Conversation SeedConversation(TestDb db, string companyId, string thread, string? contactId = null)
    {
        var conversation = new Conversation
        {
            CompanyId = companyId, ContactId = contactId, Channel = CommunicationChannel.Telegram,
            ChannelAccountId = "acct", ExternalThreadId = thread,
        };
        db.Context.Conversations.Add(conversation);
        db.Context.SaveChanges();
        return conversation;
    }

    private static Communication Message(string companyId, string conversationId, string? providerId) => new()
    {
        CompanyId = companyId, ConversationId = conversationId, Channel = CommunicationChannel.Telegram,
        Direction = CommunicationDirection.Inbound, Content = "hi", ProviderMessageId = providerId,
    };
}
