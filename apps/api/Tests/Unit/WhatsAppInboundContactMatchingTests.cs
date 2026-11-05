using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class WhatsAppPhoneMatchingNormalizerTests
{
    [Theory]
    [InlineData("+992900000001")]
    [InlineData("992900000001")]
    [InlineData("00992900000001")]
    [InlineData("+992 90 000 0001")]
    [InlineData("992 00 900000001")]
    [InlineData("900000001")]
    [InlineData("(992) 900-000-001")]
    public void TajikVariants_AllCanonicalizeToTheSameValue(string raw) =>
        Assert.Equal("992900000001", WhatsAppPhoneNumberNormalizer.NormalizeForMatching(raw));

    [Fact]
    public void NullOrBlank_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, WhatsAppPhoneNumberNormalizer.NormalizeForMatching(null));
        Assert.Equal(string.Empty, WhatsAppPhoneNumberNormalizer.NormalizeForMatching("  "));
    }
}

public class WhatsAppInboundContactMatchingTests
{
    [Theory]
    [InlineData("+992900000001")]
    [InlineData("00992900000001")]
    [InlineData("992 00 900000001")]
    [InlineData("900000001")]
    public async Task Inbound_MatchesExistingContactAcrossPhoneFormats_NoDuplicateCreated(string storedPhone)
    {
        using var db = new TestDb();
        var service = BuildService(db);
        var company = SeedCompany(db);
        SeedAccount(db, company.Id);
        var existing = new Contact { CompanyId = company.Id, FirstName = "Jamshed", Phone = storedPhone };
        db.Context.Contacts.Add(existing);
        db.Context.SaveChanges();

        await service.ProcessIncomingMessageAsync(Incoming("wamid.1", "992900000001"));

        var contact = Assert.Single(db.Context.Contacts);
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal(contact.Id, Assert.Single(db.Context.Communications).ContactId);
    }

    [Fact]
    public async Task Inbound_DoesNotMatchContactOfAnotherCompany()
    {
        using var db = new TestDb();
        var service = BuildService(db);
        var company = SeedCompany(db);
        var other = SeedCompany(db);
        SeedAccount(db, company.Id);
        db.Context.Contacts.Add(new Contact { CompanyId = other.Id, FirstName = "Other", Phone = "+992900000001" });
        db.Context.SaveChanges();

        await service.ProcessIncomingMessageAsync(Incoming("wamid.1", "992900000001"));

        Assert.Equal(2, db.Context.Contacts.Count());
        var created = Assert.Single(db.Context.Contacts, c => c.CompanyId == company.Id);
        Assert.Equal(created.Id, Assert.Single(db.Context.Communications).ContactId);
    }

    [Fact]
    public async Task Inbound_WithPreexistingVariantDuplicates_PicksOldestContact()
    {
        using var db = new TestDb();
        var service = BuildService(db);
        var company = SeedCompany(db);
        SeedAccount(db, company.Id);
        var older = new Contact { CompanyId = company.Id, FirstName = "Old", Phone = "00992900000001", CreatedAt = DateTime.UtcNow.AddDays(-5) };
        var newer = new Contact { CompanyId = company.Id, FirstName = "New", Phone = "+992900000001", CreatedAt = DateTime.UtcNow };
        db.Context.Contacts.AddRange(newer, older);
        db.Context.SaveChanges();

        await service.ProcessIncomingMessageAsync(Incoming("wamid.1", "992900000001"));

        Assert.Equal(older.Id, Assert.Single(db.Context.Communications).ContactId);
        Assert.Equal(2, db.Context.Contacts.Count());
    }

    private static IncomingWhatsAppMessage Incoming(string id, string from) =>
        new(id, "phone-number-id", from, "hi", DateTime.UtcNow);

    private static WhatsAppService BuildService(TestDb db)
    {
        var notifications = new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
        return new WhatsAppService(db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), new FakeRealtimeNotifier(),
            new AuditLogService(db.Context), notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector());
    }

    private static Company SeedCompany(TestDb db)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        db.Context.SaveChanges();
        return company;
    }

    private static void SeedAccount(TestDb db, string companyId)
    {
        db.Context.WhatsAppAccounts.Add(new WhatsAppAccount
        {
            CompanyId = companyId, PhoneNumberId = "phone-number-id", WabaId = "waba",
            EncryptedAccessToken = new FakeTokenCipher().Encrypt("t"), IsActive = true,
        });
        db.Context.SaveChanges();
    }
}

public class CommunicationsServiceTenantIsolationTests
{
    // TestDb's tenant context has no CompanyId, so the global query filter is inert here: these
    // tests prove the EXPLICIT CompanyId predicates (defence in depth) hold on their own.
    [Fact]
    public async Task ListAsync_NeverReturnsOtherCompaniesMessages()
    {
        using var db = new TestDb();
        var (mine, theirs) = Seed(db);
        var service = new CommunicationsService(db.Context, new FakeRealtimeNotifier(), new SqliteUniqueViolationDetector());

        var all = await service.ListAsync(mine.company.Id, new QueryCommunicationsRequest(null, null));
        Assert.Equal(mine.comm.Id, Assert.Single(all).Id);

        // Even when the caller passes a foreign contact id, nothing leaks.
        var crossTenant = await service.ListAsync(mine.company.Id, new QueryCommunicationsRequest(theirs.contact.Id, null));
        Assert.Empty(crossTenant);
    }

    [Fact]
    public async Task CreateNoteAsync_ForeignContact_ThrowsNotFound_AndWritesNothing()
    {
        using var db = new TestDb();
        var (mine, theirs) = Seed(db);
        var service = new CommunicationsService(db.Context, new FakeRealtimeNotifier(), new SqliteUniqueViolationDetector());

        await Assert.ThrowsAsync<BusinessOS.Application.Configurations.Exceptions.NotFoundException>(() =>
            service.CreateNoteAsync(mine.company.Id, new CreateNoteRequest(theirs.contact.Id, "x")));
        Assert.Equal(2, db.Context.Communications.Count());
    }

    private static ((Company company, Contact contact, Communication comm) mine, (Company company, Contact contact, Communication comm) theirs) Seed(TestDb db)
    {
        (Company, Contact, Communication) Make(string name)
        {
            var company = new Company { Name = name };
            db.Context.Companies.Add(company);
            db.Context.SaveChanges();
            var contact = new Contact { CompanyId = company.Id, FirstName = name };
            db.Context.Contacts.Add(contact);
            db.Context.SaveChanges();
            var conversation = new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.ManualNote, ChannelAccountId = "manual", ExternalThreadId = contact.Id };
            db.Context.Conversations.Add(conversation);
            db.Context.SaveChanges();
            var comm = new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Channel = CommunicationChannel.ManualNote, Content = name };
            db.Context.Communications.Add(comm);
            db.Context.SaveChanges();
            return (company, contact, comm);
        }

        return (Make("A"), Make("B"));
    }
}
