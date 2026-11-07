using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// B1 (second round): POST /conversations/{id}/link-contact and /create-contact for every channel.
public class ConversationLinkContactTests : IDisposable
{
    private readonly TestDb db = new();
    private readonly Company company;
    private readonly Company otherCompany;
    private readonly User me;
    private readonly ConversationContactLinker linker;

    public ConversationLinkContactTests()
    {
        company = db.Add(new Company { Name = "Acme" });
        otherCompany = db.Add(new Company { Name = "Other" });
        me = db.Add(new User { CompanyId = company.Id, Name = "Me", Email = "me@x.test", Role = Role.Owner });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var storage = new FakeFileStorageService();
        var conversations = new ConversationsService(db.Context, storage, new SqliteUniqueViolationDetector());
        var contacts = new ContactsService(db.Context, null!, new NoopLimitEnforcementService(), null!);
        linker = new ConversationContactLinker(db.Context, conversations, contacts, storage);
    }

    public void Dispose() => db.Dispose();

    private Conversation Conv(CommunicationChannel channel, string thread, string? contactId = null)
    {
        var c = db.Add(new Conversation { CompanyId = company.Id, Channel = channel, ChannelAccountId = "acct", ExternalThreadId = thread, ContactId = contactId });
        var m = new Communication
        {
            CompanyId = company.Id, ContactId = contactId ?? db.Add(new Contact { CompanyId = company.Id, FirstName = "tmp" }).Id,
            ConversationId = c.Id, Channel = channel, Direction = CommunicationDirection.Inbound, Content = "hi", Status = CommunicationStatus.Received,
        };
        db.Context.Communications.Add(m);
        db.Context.SaveChanges();
        return c;
    }

    [Theory]
    [InlineData(CommunicationChannel.Whatsapp)]
    [InlineData(CommunicationChannel.Sms)]
    [InlineData(CommunicationChannel.Email)]
    public async Task Link_attaches_an_unlinked_conversation_and_its_history_to_the_contact(CommunicationChannel channel)
    {
        var anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna", LastName = "K" });
        var conv = Conv(channel, "992900000000");
        Assert.Null(conv.ContactId);

        var dto = await linker.LinkAsync(company.Id, me.Id, conv.Id, anna.Id);

        Assert.True(dto.IsLinked);
        Assert.Equal(anna.Id, dto.ContactId);
        Assert.Equal("Anna K", dto.DisplayName);
        Assert.All(await db.Context.Communications.Where(m => m.ConversationId == conv.Id).ToListAsync(), m => Assert.Equal(anna.Id, m.ContactId));
    }

    [Fact]
    public async Task Link_is_idempotent_for_the_same_contact()
    {
        var anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        var conv = Conv(CommunicationChannel.Whatsapp, "1", anna.Id);

        var dto = await linker.LinkAsync(company.Id, me.Id, conv.Id, anna.Id);

        Assert.Equal(anna.Id, dto.ContactId);
    }

    [Fact]
    public async Task Link_rejects_a_contact_from_another_company_and_an_unknown_conversation()
    {
        var foreign = db.Add(new Contact { CompanyId = otherCompany.Id, FirstName = "Eve" });
        var conv = Conv(CommunicationChannel.Whatsapp, "2");

        await Assert.ThrowsAsync<NotFoundException>(() => linker.LinkAsync(company.Id, me.Id, conv.Id, foreign.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => linker.LinkAsync(company.Id, me.Id, "nope", foreign.Id));
        Assert.Null((await db.Context.Conversations.SingleAsync(c => c.Id == conv.Id)).ContactId);
    }

    [Fact]
    public async Task Link_cannot_reach_a_conversation_of_another_company()
    {
        var anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        var theirs = db.Add(new Conversation { CompanyId = otherCompany.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "a", ExternalThreadId = "x" });

        await Assert.ThrowsAsync<NotFoundException>(() => linker.LinkAsync(company.Id, me.Id, theirs.Id, anna.Id));
    }

    [Fact]
    public async Task Notes_cannot_be_moved_to_another_contact()
    {
        var anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        var bob = db.Add(new Contact { CompanyId = company.Id, FirstName = "Bob" });
        var note = Conv(CommunicationChannel.ManualNote, anna.Id, anna.Id);

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => linker.LinkAsync(company.Id, me.Id, note.Id, bob.Id));
        Assert.Equal("conversation_not_linkable", ex.Code);
    }

    [Fact]
    public async Task CreateAndLink_creates_the_contact_in_the_company_and_links_the_conversation()
    {
        var conv = Conv(CommunicationChannel.Whatsapp, "992911111111");

        var result = await linker.CreateAndLinkAsync(company.Id, me.Id, Role.Owner, null, conv.Id,
            new CreateConversationContactRequest("  Dilshod ", "R", "+992911111111", "d@x.test"));

        Assert.Equal("Dilshod", result.Contact.FirstName);
        Assert.Equal(result.Contact.Id, result.Conversation.ContactId);
        var stored = await db.Context.Contacts.SingleAsync(c => c.Id == result.Contact.Id);
        Assert.Equal(company.Id, stored.CompanyId);
    }

    [Fact]
    public async Task CreateAndLink_for_a_missing_conversation_creates_no_contact()
    {
        var before = await db.Context.Contacts.CountAsync();

        await Assert.ThrowsAsync<NotFoundException>(() =>
            linker.CreateAndLinkAsync(company.Id, me.Id, Role.Owner, null, "nope", new CreateConversationContactRequest("X")));

        Assert.Equal(before, await db.Context.Contacts.CountAsync());
    }

    [Fact]
    public void Request_validators_require_a_contact_id_and_a_first_name()
    {
        Assert.False(new LinkConversationContactRequestValidator().Validate(new LinkConversationContactRequest("")).IsValid);
        Assert.False(new CreateConversationContactRequestValidator().Validate(new CreateConversationContactRequest("")).IsValid);
        Assert.False(new CreateConversationContactRequestValidator().Validate(new CreateConversationContactRequest("A", Email: "nope")).IsValid);
        Assert.True(new CreateConversationContactRequestValidator().Validate(new CreateConversationContactRequest("A", Email: "a@b.co")).IsValid);
    }
}

public class ConversationFolderTests
{
    [Fact]
    public async Task Instagram_folder_filter_is_refused_with_channel_feature_not_supported_and_dto_folder_is_null()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "A" });
        var me = db.Add(new User { CompanyId = company.Id, Name = "Me", Email = "m@x.test", Role = Role.Owner });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var service = new ConversationsService(db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector());
        var conv = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Instagram, ChannelAccountId = "a", ExternalThreadId = "t" });

        var ex = await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() =>
            service.ListAsync(company.Id, me.Id, new QueryConversationsRequest(Channel: CommunicationChannel.Instagram, Folder: "requests")));

        Assert.Equal("channel_feature_not_supported", ex.Code);
        Assert.Null((await service.GetAsync(company.Id, me.Id, conv.Id)).Folder);
    }
}
