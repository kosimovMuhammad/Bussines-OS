using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Analytics;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// ABC analysis (clients by money received, products by invoice lines) and lost / sleeping clients.
public class ClientAnalyticsTests
{
    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private static readonly DateTime Now = new(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc);

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Sales { get; }
        public Pipeline Pipeline { get; }
        public ClientAnalyticsService Service { get; }
        private int invoiceNo;

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Sales = Db.Add(new User { CompanyId = Company.Id, Name = "Farrukh", Email = "f@acme.tj", Role = Role.Sales });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, Owner.Id);
            Pipeline = PipelineSupport.EnsureDefaultAsync(Db.Context, Company.Id, CancellationToken.None).GetAwaiter().GetResult();
            Service = new ClientAnalyticsService(Db.Context, new ManualClock(Now));
        }

        public PipelineStage Stage(PipelineStageType type) => PipelineSupport.Ordered(Pipeline).First(s => s.Type == type);

        public Contact Contact(string name, ClientCompany? company = null, string? ownerId = null) =>
            Db.Add(new Contact { CompanyId = Company.Id, FirstName = name, ClientCompanyId = company?.Id, OwnerId = ownerId, Phone = "+99290000000" });

        public ClientCompany Firm(string name) => Db.Add(new ClientCompany { CompanyId = Company.Id, Name = name, NormalizedName = ClientCompany.Normalize(name) });

        public Invoice Paid(Contact c, decimal amount, int daysAgo, InvoiceStatus status = InvoiceStatus.Paid, string? dealId = null)
        {
            var inv = Db.Add(new Invoice
            {
                CompanyId = Company.Id, ContactId = c.Id, InvoiceNumber = $"T-{++invoiceNo}", Amount = amount, Status = status,
                IssueDate = Now.AddDays(-daysAgo), DueDate = Now.AddDays(-daysAgo + 10), DealId = dealId,
            });
            Db.Add(new Payment { CompanyId = Company.Id, InvoiceId = inv.Id, Amount = amount, PaidAt = Now.AddDays(-daysAgo) });
            return inv;
        }

        public Deal Deal(Contact c, PipelineStageType type, decimal value, int daysAgo)
        {
            var stage = Stage(type);
            var d = Db.Add(new Deal
            {
                CompanyId = Company.Id, ContactId = c.Id, Title = "D", Value = value, PipelineId = Pipeline.Id, StageId = stage.Id,
                UpdatedAt = Now.AddDays(-daysAgo),
            });
            Db.Add(new DealStageHistory { CompanyId = Company.Id, DealId = d.Id, ToStageId = stage.Id, ToStageName = stage.Name, ChangedAt = Now.AddDays(-daysAgo) });
            return d;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task AbcClients_SumsCompanies_CountsUninvoicedWins_AndClassifiesBy80And95()
    {
        using var s = new Sut();
        var pamir = s.Firm("Pamir Stroy");
        var nigina = s.Contact("Nigina", pamir);
        var dilshod = s.Contact("Dilshod", pamir);
        var abror = s.Contact("Abror");
        var sino = s.Contact("Sino");
        var zarina = s.Contact("Zarina");

        s.Paid(nigina, 4000, 10);
        s.Paid(dilshod, 3000, 20);                       // Pamir: 7000
        s.Deal(abror, PipelineStageType.Won, 2000, 30);  // won, never invoiced: counts
        var invoiced = s.Deal(sino, PipelineStageType.Won, 9999, 40);
        s.Paid(sino, 600, 40, dealId: invoiced.Id);      // the deal has an invoice: only the payment counts
        s.Paid(zarina, 400, 5);
        s.Paid(zarina, 5000, 500);                       // outside the 12-month default period
        s.Paid(zarina, 777, 3, InvoiceStatus.Cancelled); // cancelled invoices never count

        var report = await s.Service.AbcClientsAsync(s.Company.Id, null, null);

        Assert.Equal(10000m, report.Total);
        Assert.Equal(["Pamir Stroy", "Abror", "Sino", "Zarina"], report.Rows.Select(r => r.Name));
        Assert.Equal(["A", "A", "B", "C"], report.Rows.Select(r => r.Class));
        var first = report.Rows[0];
        Assert.Equal("company", first.Kind);
        Assert.Equal(pamir.Id, first.Id);
        Assert.Equal(2, first.Purchases);
        Assert.Equal(70m, first.SharePercent);
        Assert.Equal(96m, report.Rows[2].CumulativePercent);
        Assert.Equal("contact", report.Rows[1].Kind);
        var a = report.Classes.Single(c => c.Class == "A");
        Assert.Equal(2, a.Count);
        Assert.Equal(90m, a.SharePercent);
        Assert.Equal(new DateOnly(2025, 11, 21), report.From);
    }

    [Fact]
    public async Task AbcProducts_FromBilledInvoiceLines_GroupedByProductOrName()
    {
        using var s = new Sut();
        var cement = s.Db.Add(new Product { CompanyId = s.Company.Id, Name = "Cement M400", Sku = "C400", Price = 65 });
        var client = s.Contact("Client");
        var sent = s.Paid(client, 0, 5, InvoiceStatus.Sent);
        var draft = s.Paid(client, 0, 5, InvoiceStatus.Draft);
        s.Db.Context.InvoiceLineItems.AddRange(
            new InvoiceLineItem { InvoiceId = sent.Id, ProductId = cement.Id, Name = "Cement M400", Quantity = 40, UnitPrice = 65 },
            new InvoiceLineItem { InvoiceId = sent.Id, Name = "Delivery", Quantity = 1, UnitPrice = 300, DiscountPercent = 10 },
            new InvoiceLineItem { InvoiceId = sent.Id, Name = " delivery ", Quantity = 1, UnitPrice = 100 },
            new InvoiceLineItem { InvoiceId = draft.Id, ProductId = cement.Id, Name = "Cement M400", Quantity = 1000, UnitPrice = 65 });
        s.Db.Context.SaveChanges();

        var report = await s.Service.AbcProductsAsync(s.Company.Id, null, null);

        Assert.Equal(2, report.Rows.Count);
        Assert.Equal("Cement M400", report.Rows[0].Name);
        Assert.Equal(2600m, report.Rows[0].Revenue);
        Assert.Equal(40m, report.Rows[0].Quantity);
        Assert.Equal(cement.Id, report.Rows[0].Id);
        Assert.Equal(370m, report.Rows[1].Revenue); // 270 + 100, same name
        Assert.Null(report.Rows[1].Id);
    }

    [Fact]
    public async Task AbcProducts_IncludeGoodsOfWonDealsThatWereNeverInvoiced()
    {
        using var s = new Sut();
        var rebar = s.Db.Add(new Product { CompanyId = s.Company.Id, Name = "Rebar", Sku = "RB", Price = 100 });
        var client = s.Contact("Client");
        var won = s.Deal(client, PipelineStageType.Won, 1000, 10);
        var wonInvoiced = s.Deal(client, PipelineStageType.Won, 1000, 10);
        s.Paid(client, 0, 10, InvoiceStatus.Draft, dealId: wonInvoiced.Id);
        var open = s.Deal(client, PipelineStageType.Open, 1000, 10);
        var old = s.Deal(client, PipelineStageType.Won, 1000, 500);
        foreach (var d in new[] { won, wonInvoiced, open, old })
        {
            s.Db.Context.DealProductRows.Add(new DealProductRow { DealId = d.Id, ProductId = rebar.Id, Name = "Rebar", Quantity = 10, UnitPrice = 100 });
        }

        s.Db.Context.SaveChanges();

        var report = await s.Service.AbcProductsAsync(s.Company.Id, null, null);

        var row = Assert.Single(report.Rows);
        Assert.Equal(1000m, row.Revenue); // only the won, uninvoiced deal inside the period
        Assert.Equal(10m, row.Quantity);
        Assert.Equal(1, row.Purchases);
    }

    [Fact]
    public async Task Lost_ListsQuietBuyers_LongGoneAndPastTheirRhythm_ButNotThoseBeingWorked()
    {
        using var s = new Sut();
        var gone = s.Contact("Gone", ownerId: s.Sales.Id);
        s.Paid(gone, 9000, 200);
        s.Paid(gone, 1000, 120);

        var regular = s.Contact("Regular");           // bought every ~10 days, silent for 45
        s.Paid(regular, 100, 65);
        s.Paid(regular, 100, 55);
        s.Paid(regular, 100, 45);

        var active = s.Contact("Active");
        s.Paid(active, 500, 10);

        var worked = s.Contact("Worked");             // quiet, but a manager already has a deal open with them
        s.Paid(worked, 5000, 300);
        s.Deal(worked, PipelineStageType.Open, 1000, 2);

        var tasked = s.Contact("Tasked");
        s.Paid(tasked, 50, 150);
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "Call", ContactId = tasked.Id, Status = TaskItemStatus.Todo });

        var result = await s.Service.LostClientsAsync(s.Company.Id, null);

        Assert.Equal(90, result.MinDays);
        Assert.Equal(["Gone", "Regular", "Tasked"], result.Rows.Select(r => r.Name));
        var g = result.Rows[0];
        Assert.Equal("lost", g.Status);
        Assert.Equal(120, g.DaysSince);
        Assert.Equal(10000m, g.LifetimeRevenue);
        Assert.Equal(80, g.AverageIntervalDays);
        Assert.Equal("Farrukh", g.OwnerName);
        Assert.Equal("sleeping", result.Rows[1].Status);
        Assert.Equal(10, result.Rows[1].AverageIntervalDays);
        Assert.True(result.Rows[2].HasOpenTask);
        Assert.False(g.HasOpenTask);
        Assert.Equal(10350m, result.RevenueAtRisk);

        var strict = await s.Service.LostClientsAsync(s.Company.Id, 180);
        Assert.Equal(["Regular"], strict.Rows.Select(r => r.Name)); // only the rhythm rule left
    }

    [Fact]
    public async Task FollowUpTasks_GoToTheContactOwner_DueAtTenLocal()
    {
        using var s = new Sut();
        var owned = s.Contact("Owned", ownerId: s.Sales.Id);
        var orphan = s.Contact("Orphan");

        var result = await s.Service.CreateFollowUpTasksAsync(s.Company.Id, s.Owner.Id,
            new FollowUpTasksRequest([owned.Id, orphan.Id, "missing"], "Call back", 2));

        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(s.Sales.Id, s.Db.Context.Tasks.Single(t => t.ContactId == owned.Id).AssignedTo);
        var task = s.Db.Context.Tasks.Single(t => t.ContactId == orphan.Id);
        Assert.Equal(s.Owner.Id, task.AssignedTo);
        Assert.Equal(new DateTime(2026, 11, 22, 5, 0, 0, DateTimeKind.Utc), task.DueDate); // 10:00 in Dushanbe
        Assert.Equal(TaskPriority.High, task.Priority);
        Assert.False(new FollowUpTasksRequestValidator().Validate(new FollowUpTasksRequest([], "x", 1)).IsValid);
    }
}
