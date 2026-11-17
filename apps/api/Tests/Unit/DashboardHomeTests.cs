using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// Home dashboard: KPIs, funnel, branches vs plan, overdue invoices, today's tasks/meetings, branch filter, reminders.
public class DashboardHomeTests
{
    // Monday 16 Nov 2026, 13:00 in Dushanbe (UTC+5).
    private static readonly DateTime Now = new(2026, 11, 16, 8, 0, 0, DateTimeKind.Utc);

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User User { get; }
        public Branch Dushanbe { get; }
        public Branch Khujand { get; }
        public Contact Somon { get; }
        public Contact Varzob { get; }
        public FakeEmailService Email { get; } = new();
        public FakeWhatsAppService WhatsApp { get; } = new();
        public DashboardHomeService Service { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            User = Db.Add(new User { CompanyId = Company.Id, Name = "Farhod Rahimov", Email = "f@acme.tj", Role = Role.Owner });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, User.Id);
            Dushanbe = Db.Add(new Branch { CompanyId = Company.Id, Name = "Душанбе", IsHeadquarters = true, MonthlyRevenueTarget = 10000 });
            Khujand = Db.Add(new Branch { CompanyId = Company.Id, Name = "Худжанд" });
            Somon = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Нигина", CompanyName = "Сомон Трейд", BranchId = Dushanbe.Id, Phone = "+992900000001" });
            Varzob = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Чамшед", CompanyName = "Варзоб Строй", BranchId = Khujand.Id });
            Service = new DashboardHomeService(Db.Context, Email, WhatsApp);
        }

        public Deal Deal(Contact c, string title, decimal value, DealStage stage, DateTime updated, int probability = 50) =>
            Db.Add(new Deal { CompanyId = Company.Id, ContactId = c.Id, Title = title, Value = value, Stage = stage, Probability = probability, CreatedAt = updated, UpdatedAt = updated });

        public Invoice Invoice(Contact c, string number, decimal amount, InvoiceStatus status, DateTime due) =>
            Db.Add(new Invoice { CompanyId = Company.Id, ContactId = c.Id, InvoiceNumber = number, Amount = amount, Currency = "TJS", Status = status, IssueDate = due.AddDays(-14), DueDate = due });

        public void Pay(Invoice i, decimal amount, DateTime at) =>
            Db.Add(new Payment { CompanyId = Company.Id, InvoiceId = i.Id, Amount = amount, PaidAt = at });

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Kpis_Funnel_And_Finance_ComeFromRealRecords()
    {
        using var s = new Sut();
        s.Deal(s.Somon, "Поставка", 6000, DealStage.Won, Now.AddDays(-3));
        s.Deal(s.Varzob, "Ремонт", 4000, DealStage.Won, Now.AddDays(-20)); // October (previous month)
        s.Deal(s.Varzob, "Склад", 2000, DealStage.Lost, Now.AddDays(-5));
        s.Deal(s.Somon, "Логистика", 10000, DealStage.Negotiation, Now.AddDays(-2), probability: 80);

        var paid = s.Invoice(s.Somon, "1180", 3000, InvoiceStatus.Paid, Now.AddDays(-10));
        s.Pay(paid, 3000, Now.AddDays(-2));
        var late = s.Invoice(s.Varzob, "1179", 5100, InvoiceStatus.Sent, Now.AddDays(-3)); // past due => overdue
        s.Pay(late, 100, Now.AddDays(-40));
        s.Invoice(s.Somon, "1190", 2500, InvoiceStatus.Sent, Now.AddDays(10));

        var home = await s.Service.GetAsync(s.Company.Id, s.User.Id, null, Now);

        var revenue = home.Kpis.Single(k => k.Key == "revenue");
        Assert.Equal(6000, revenue.Value);
        Assert.Equal(1, revenue.Count);
        Assert.Equal(50m, revenue.ChangePercent); // 6000 vs 4000
        Assert.Equal(8, revenue.Trend.Count);

        Assert.Equal(3000, home.Kpis.Single(k => k.Key == "received").Value);
        Assert.Equal(2500, home.Kpis.Single(k => k.Key == "outstanding").Value);
        var overdue = home.Kpis.Single(k => k.Key == "overdue");
        Assert.Equal(5000, overdue.Value); // what is still unpaid
        Assert.Equal(1, overdue.Count);

        Assert.Equal(10000, home.Funnel.OpenValue);
        Assert.Equal(67, home.Funnel.ConversionPercent); // 2 won / (2 won + 1 lost) in the last 30 days
        var negotiation = home.Funnel.Stages.Single(x => x.Stage == "Negotiation");
        Assert.Equal("Сомон Трейд", negotiation.TopDeals.Single().Client);

        var invoice = Assert.Single(home.Finance.OverdueInvoices);
        Assert.Equal(("1179", "Варзоб Строй", 3), (invoice.Number, invoice.Client, invoice.DaysOverdue));
        Assert.Equal(1, home.Greeting.OverdueInvoices);
        Assert.Equal(1, home.Forecast.FinalStageDeals);
        Assert.Equal(12, home.Revenue.Months.Count);
        Assert.Equal("2026-11", home.Revenue.Months[^1].Period);
        Assert.Equal(3000, home.Revenue.Months[^1].Paid);
        Assert.Contains(home.Activity, a => a.Kind == "payment" && a.Subtitle == "Сомон Трейд");
    }

    [Fact]
    public async Task Branches_ShowPlanProgress_AndTheFilterLimitsTheNumbers()
    {
        using var s = new Sut();
        var a = s.Invoice(s.Somon, "1", 8000, InvoiceStatus.Paid, Now);
        s.Pay(a, 8000, Now.AddDays(-1));
        var b = s.Invoice(s.Varzob, "2", 1000, InvoiceStatus.Paid, Now);
        s.Pay(b, 1000, Now.AddDays(-1));

        var all = await s.Service.GetAsync(s.Company.Id, s.User.Id, null, Now);
        var dushanbe = all.Branches.Single(x => x.Name == "Душанбе");
        Assert.Equal((8000m, 80), (dushanbe.Revenue, dushanbe.Percent!.Value));
        Assert.Null(all.Branches.Single(x => x.Name == "Худжанд").Percent); // no plan set

        var khujand = await s.Service.GetAsync(s.Company.Id, s.User.Id, s.Khujand.Id, Now);
        Assert.Equal(1000, khujand.Kpis.Single(k => k.Key == "received").Value);
        Assert.Empty(khujand.Branches);

        await Assert.ThrowsAsync<NotFoundException>(() => s.Service.GetAsync(s.Company.Id, s.User.Id, "missing", Now));
    }

    [Fact]
    public async Task TodaysMeetingsAndMyTasks_UseTheCompanyDay()
    {
        using var s = new Sut();
        s.Db.Add(new Meeting { CompanyId = s.Company.Id, Title = "Поставка материалов", ContactId = s.Varzob.Id, OrganizerId = s.User.Id, StartAt = Now.AddHours(1), EndAt = Now.AddHours(2) });
        s.Db.Add(new Meeting { CompanyId = s.Company.Id, Title = "Tomorrow", OrganizerId = s.User.Id, StartAt = Now.AddHours(20), EndAt = Now.AddHours(21) });
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "Отправить предложение", AssignedTo = s.User.Id, DueDate = Now.AddHours(-1), Priority = TaskPriority.Urgent });
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "Позвонить Мадине", AssignedTo = s.User.Id, DueDate = Now.AddHours(3) });
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "Next week", AssignedTo = s.User.Id, DueDate = Now.AddDays(7) });
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "Done", Status = TaskItemStatus.Completed, UpdatedAt = Now.AddDays(-1) });

        var home = await s.Service.GetAsync(s.Company.Id, s.User.Id, null, Now);

        var meeting = Assert.Single(home.Meetings);
        Assert.Equal(("Варзоб Строй", "Farhod Rahimov"), (meeting.Client, meeting.OwnerName));
        Assert.Equal(["Отправить предложение", "Позвонить Мадине"], home.Tasks.MyToday.Select(t => t.Title));
        Assert.True(home.Tasks.MyToday[0].Overdue);
        Assert.Equal((3, 1, 4), (home.Tasks.ByStatus["Todo"], home.Tasks.ByStatus["Completed"], home.Tasks.Total));
        Assert.Equal(1, home.Tasks.Overdue);
        Assert.Equal(1, home.Tasks.ByPriority["Urgent"]);
        Assert.Equal(1, home.Greeting.MeetingsToday);
    }

    [Fact]
    public async Task Remind_UsesWhatsApp_WhenThereIsNoMailbox_AndRemembersIt()
    {
        using var s = new Sut();
        s.Db.Add(new WhatsAppAccount { CompanyId = s.Company.Id, PhoneNumberId = "1", WabaId = "w", DisplayPhoneNumber = "+992", EncryptedAccessToken = "x" });
        var late = s.Invoice(s.Somon, "1184", 9800, InvoiceStatus.Overdue, Now.AddDays(-5));

        var result = await s.Service.RemindAsync(s.Company.Id, s.User.Id, late.Id);

        Assert.Equal("whatsapp", result.Channel);
        var sent = Assert.Single(s.WhatsApp.SentMessages);
        Assert.Contains("1184", sent.Message);
        Assert.Contains("9 800 TJS", sent.Message);
        Assert.NotNull((await s.Service.GetAsync(s.Company.Id, s.User.Id, null, Now)).Finance.OverdueInvoices.Single().LastRemindedAt);

        // No e-mail, no phone, nothing connected: a clear error instead of a silent no-op.
        var other = s.Invoice(s.Varzob, "1179", 5100, InvoiceStatus.Overdue, Now.AddDays(-3));
        var error = await Assert.ThrowsAsync<CodedAppException>(() => s.Service.RemindAsync(s.Company.Id, s.User.Id, other.Id));
        Assert.Equal("no_reminder_channel", error.Code);
    }

    [Fact]
    public void Helpers_ChangeAndWeeklyBuckets()
    {
        Assert.Null(DashboardHomeService.Change(10, 0));
        Assert.Equal(-25m, DashboardHomeService.Change(75, 100));
        var weeks = DashboardHomeService.Weekly([(Now.AddDays(-1), 5m), (Now.AddDays(-55), 2m), (Now.AddDays(-90), 9m)], Now.AddDays(-56));
        Assert.Equal(2m, weeks[0]);
        Assert.Equal(5m, weeks[7]);
        Assert.Equal(7m, weeks.Sum());
        Assert.Equal("Сомон Трейд", DashboardHomeService.ClientName(" Сомон Трейд ", "a", "b"));
        Assert.Equal("Нигина С", DashboardHomeService.ClientName(null, "Нигина", "С"));
    }
}
