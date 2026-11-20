using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Client companies (B2B): people linked by company name, deals and debt summed across them.
public class ClientCompaniesTests
{
    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public ClientCompaniesService Service { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            var user = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, user.Id);
            Service = new ClientCompaniesService(Db.Context);
        }

        public Contact Person(string name, string? company) =>
            Db.Add(new Contact { CompanyId = Company.Id, FirstName = name, CompanyName = company });

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Import_GroupsContactsByCompanyName_IgnoringCaseAndSpaces()
    {
        using var s = new Sut();
        s.Person("Нигина", "Помир Строй");
        s.Person("Ҷамшед", " помир строй ");
        s.Person("Анвар", "Помир Строй");
        s.Person("Зарина", "Варзоб");
        s.Person("Solo", null);

        var result = await s.Service.ImportFromContactsAsync(s.Company.Id);

        Assert.Equal(2, result.Created);
        Assert.Equal(4, result.Linked);
        s.Db.Context.ChangeTracker.Clear();
        var pomir = s.Db.Context.ClientCompanies.Single(c => c.NormalizedName == "помир строй");
        Assert.Equal("Помир Строй", pomir.Name); // the most common spelling
        Assert.Equal(3, s.Db.Context.Contacts.Count(c => c.ClientCompanyId == pomir.Id));
        Assert.All(s.Db.Context.Contacts.Where(c => c.ClientCompanyId == pomir.Id), c => Assert.Equal("Помир Строй", c.CompanyName));

        // running it again creates nothing new
        Assert.Equal(new ImportClientCompaniesResult(0, 0), await s.Service.ImportFromContactsAsync(s.Company.Id));
    }

    [Fact]
    public async Task Create_PullsInPeopleWithThatName_AndNamesAreUnique()
    {
        using var s = new Sut();
        var a = s.Person("Нигина", "ҶДММ Сомон");
        var created = await s.Service.CreateAsync(s.Company.Id, new CreateClientCompanyRequest("ҶДММ Сомон", TaxId: "020012345"));

        Assert.Equal(1, created.ContactCount);
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(created.Id, s.Db.Context.Contacts.Single(c => c.Id == a.Id).ClientCompanyId);

        var dup = await Assert.ThrowsAsync<CodedAppException>(() => s.Service.CreateAsync(s.Company.Id, new CreateClientCompanyRequest(" ҷдмм сомон")));
        Assert.Equal("company_exists", dup.Code);
    }

    [Fact]
    public async Task Detail_SumsOpenDealsWonAndDebtOfAllItsPeople()
    {
        using var s = new Sut();
        var a = s.Person("Нигина", "Сомон");
        var b = s.Person("Ҷамшед", "Сомон");
        s.Person("Other", "Варзоб");
        await s.Service.ImportFromContactsAsync(s.Company.Id);
        var somon = s.Db.Context.ClientCompanies.Single(c => c.Name == "Сомон");

        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = a.Id, Title = "Open", Value = 1000, Stage = DealStage.Proposal });
        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = b.Id, Title = "Won", Value = 5000, Stage = DealStage.Won });
        var late = s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = a.Id, InvoiceNumber = "1", Amount = 800, Status = InvoiceStatus.Sent, DueDate = DateTime.UtcNow.AddDays(-3) });
        s.Db.Add(new Payment { CompanyId = s.Company.Id, InvoiceId = late.Id, Amount = 300 });
        s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = b.Id, InvoiceNumber = "2", Amount = 200, Status = InvoiceStatus.Sent, DueDate = DateTime.UtcNow.AddDays(5) });
        s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = b.Id, InvoiceNumber = "3", Amount = 999, Status = InvoiceStatus.Paid, DueDate = DateTime.UtcNow.AddDays(-9) });

        var detail = await s.Service.GetAsync(s.Company.Id, somon.Id);

        Assert.Equal(2, detail.Contacts.Count);
        Assert.Equal(1, detail.Company.OpenDeals);
        Assert.Equal(1000, detail.Company.OpenDealsValue);
        Assert.Equal(5000, detail.Company.WonValue);
        Assert.Equal(700, detail.Company.Debt);    // 500 left on #1 + 200 on #2
        Assert.Equal(500, detail.Company.Overdue); // only #1 is past due
        Assert.Equal(3, detail.Invoices.Count);

        var list = await s.Service.ListAsync(s.Company.Id, new QueryClientCompaniesRequest("сом"));
        Assert.Equal(700, Assert.Single(list.Data).Debt);
    }

    [Fact]
    public async Task Rename_UpdatesItsPeople_Delete_KeepsThem()
    {
        using var s = new Sut();
        var a = s.Person("Нигина", "Сомон");
        var created = await s.Service.CreateAsync(s.Company.Id, new CreateClientCompanyRequest("Сомон"));

        await s.Service.UpdateAsync(s.Company.Id, created.Id, new UpdateClientCompanyRequest("Сомон Трейд"));
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal("Сомон Трейд", s.Db.Context.Contacts.Single(c => c.Id == a.Id).CompanyName);

        await s.Service.RemoveAsync(s.Company.Id, created.Id);
        s.Db.Context.ChangeTracker.Clear();
        var person = s.Db.Context.Contacts.Single(c => c.Id == a.Id);
        Assert.Null(person.ClientCompanyId);
        Assert.Equal("Сомон Трейд", person.CompanyName);
    }

    [Fact]
    public async Task Match_LinksByName_AndUnlinksWhenCleared()
    {
        using var s = new Sut();
        var created = await s.Service.CreateAsync(s.Company.Id, new CreateClientCompanyRequest("Сомон"));
        var c = new Contact { CompanyName = " СОМОН " };
        await ClientCompaniesService.MatchAsync(s.Db.Context, c, CancellationToken.None);
        Assert.Equal(created.Id, c.ClientCompanyId);
        c.CompanyName = "";
        await ClientCompaniesService.MatchAsync(s.Db.Context, c, CancellationToken.None);
        Assert.Null(c.ClientCompanyId);
    }
}
