using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Settings;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Optional "first message creates a Lead deal" automation, exercised through the real inbound WhatsApp path.
public class AutoLeadDealsTests
{
    private static WhatsAppService BuildService(TestDb db)
    {
        var notifications = new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
        return new WhatsAppService(db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), new FakeRealtimeNotifier(),
            new AuditLogService(db.Context), notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector());
    }

    private static Company Seed(TestDb db, bool autoLead, params Role[] users)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        db.Context.CompanySettings.Add(new CompanySettings { CompanyId = company.Id, AutoCreateLeadDeals = autoLead });
        db.Context.WhatsAppAccounts.Add(new WhatsAppAccount
        {
            CompanyId = company.Id, PhoneNumberId = "phone-number-id", WabaId = "waba",
            EncryptedAccessToken = new FakeTokenCipher().Encrypt("t"), IsActive = true,
        });
        var created = DateTime.UtcNow.AddDays(-10);
        for (var i = 0; i < users.Length; i++)
        {
            db.Context.Users.Add(new User
            {
                CompanyId = company.Id, Name = $"u{i}", Email = $"u{i}@acme.test", Role = users[i], Status = UserStatus.Active,
                CreatedAt = created.AddMinutes(i),
            });
        }

        db.Context.SaveChanges();
        return company;
    }

    private static Task Inbound(WhatsAppService s, string id, string from) =>
        s.ProcessIncomingMessageAsync(new IncomingWhatsAppMessage(id, "phone-number-id", from, "hi", DateTime.UtcNow, "Anna"));

    [Fact]
    public async Task Off_ByDefault_NoDealIsCreated()
    {
        using var db = new TestDb();
        Seed(db, autoLead: false, Role.Sales);

        await Inbound(BuildService(db), "w1", "992900000001");

        Assert.Single(db.Context.Contacts);
        Assert.Empty(db.Context.Deals);
    }

    [Fact]
    public void Setting_DefaultsToOff()
    {
        Assert.False(new CompanySettings().AutoCreateLeadDeals);
        Assert.False(new CompanySettingsDto("a", "UTC", "en", "TJS").AutoCreateLeadDeals);
    }

    [Fact]
    public async Task On_FirstMessageFromANewContact_CreatesALeadDealOnTheDefaultPipeline()
    {
        using var db = new TestDb();
        var company = Seed(db, autoLead: true, Role.Sales);

        await Inbound(BuildService(db), "w1", "992900000001");

        var contact = Assert.Single(db.Context.Contacts);
        var deal = Assert.Single(db.Context.Deals.Include(d => d.PipelineStage).Include(d => d.Pipeline));
        Assert.Equal(contact.Id, deal.ContactId);
        Assert.Equal(company.Id, deal.CompanyId);
        Assert.Equal("New lead: Anna", deal.Title);
        Assert.Equal(DealStage.Lead, deal.Stage);
        Assert.Equal("Lead", deal.PipelineStage!.Name);
        Assert.True(deal.Pipeline!.IsDefault);
        var history = Assert.Single(db.Context.DealStageHistory);
        Assert.Equal(deal.Id, history.DealId);
        Assert.Null(history.ChangedById);
    }

    [Fact]
    public async Task On_SecondMessageFromTheSameContact_DoesNotCreateAnotherDeal()
    {
        using var db = new TestDb();
        Seed(db, autoLead: true, Role.Sales);
        var service = BuildService(db);

        await Inbound(service, "w1", "992900000001");
        await Inbound(service, "w2", "992900000001");

        Assert.Single(db.Context.Contacts);
        Assert.Single(db.Context.Deals);
        Assert.Equal(2, db.Context.Communications.Count());
    }

    [Fact]
    public async Task On_AnExistingContact_NoDealIsCreated()
    {
        using var db = new TestDb();
        var company = Seed(db, autoLead: true, Role.Sales);
        db.Context.Contacts.Add(new Contact { CompanyId = company.Id, FirstName = "Known", Phone = "+992900000001" });
        db.Context.SaveChanges();

        await Inbound(BuildService(db), "w1", "992900000001");

        Assert.Empty(db.Context.Deals);
    }

    [Fact]
    public async Task On_DealsAreAssignedRoundRobinToSalesUsersOnly_InCreationOrder()
    {
        using var db = new TestDb();
        // Creation order: Admin (never), Sales A, Manager (never), Sales B
        Seed(db, autoLead: true, Role.Admin, Role.Sales, Role.Manager, Role.Sales);
        var sales = db.Context.Users.Where(u => u.Role == Role.Sales).OrderBy(u => u.CreatedAt).Select(u => u.Id).ToList();
        var service = BuildService(db);

        var owners = new List<string?>();
        var seen = new HashSet<string>();
        for (var i = 1; i <= 5; i++)
        {
            await Inbound(service, $"w{i}", $"99290000000{i}");
            var fresh = Assert.Single(db.Context.Deals.ToList(), d => !seen.Contains(d.Id));
            seen.Add(fresh.Id);
            owners.Add(fresh.OwnerId);
        }

        Assert.Equal([sales[0], sales[1], sales[0], sales[1], sales[0]], owners);
    }

    [Fact]
    public async Task On_ANewSalesUserJoiningMidRotation_ContinuesAfterTheLastAssignee()
    {
        using var db = new TestDb();
        var company = Seed(db, autoLead: true, Role.Sales, Role.Sales);
        var sales = db.Context.Users.OrderBy(u => u.CreatedAt).Select(u => u.Id).ToList();
        var service = BuildService(db);

        await Inbound(service, "w1", "992900000001"); // -> sales[0]
        db.Context.Users.Add(new User { CompanyId = company.Id, Name = "late", Email = "late@acme.test", Role = Role.Sales, Status = UserStatus.Active });
        db.Context.SaveChanges();
        await Inbound(service, "w2", "992900000002"); // -> sales[1]
        await Inbound(service, "w3", "992900000003"); // -> the late joiner

        var owners = db.Context.Deals.Select(d => d.OwnerId).ToList();
        Assert.Contains(sales[0], owners);
        Assert.Contains(sales[1], owners);
        Assert.Equal(3, owners.Distinct().Count());
    }

    [Fact]
    public async Task On_NoActiveSalesUser_TheDealIsUnassigned_AndOtherCompaniesUsersAreIgnored()
    {
        using var db = new TestDb();
        var mine = Seed(db, autoLead: true, Role.Manager);
        var other = new Company { Name = "Other" };
        db.Context.Companies.Add(other);
        db.Context.Users.Add(new User { CompanyId = other.Id, Name = "x", Email = "x@other.test", Role = Role.Sales, Status = UserStatus.Active });
        db.Context.Users.Add(new User { CompanyId = mine.Id, Name = "off", Email = "off@acme.test", Role = Role.Sales, Status = UserStatus.Suspended });
        db.Context.SaveChanges();

        await Inbound(BuildService(db), "w1", "992900000001");

        Assert.Null(Assert.Single(db.Context.Deals).OwnerId);
    }
}
