using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Entities;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// The chat's right panel lists a contact's deals / tasks / meetings.
public class ContactScopedListsTests
{
    [Fact]
    public async Task Deals_CanBeFilteredByContact()
    {
        using var db = new TestDb();
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        var a = new Contact { CompanyId = company.Id, FirstName = "A" };
        var b = new Contact { CompanyId = company.Id, FirstName = "B" };
        db.Context.Contacts.AddRange(a, b);
        db.Context.Deals.AddRange(
            new Deal { CompanyId = company.Id, ContactId = a.Id, Title = "A1" },
            new Deal { CompanyId = company.Id, ContactId = a.Id, Title = "A2" },
            new Deal { CompanyId = company.Id, ContactId = b.Id, Title = "B1" });
        db.Context.SaveChanges();
        var service = new DealsService(db.Context, null!, null!, null!);

        var forA = await service.ListAsync(company.Id, new QueryDealsRequest(null, null, ContactId: a.Id));
        var all = await service.ListAsync(company.Id, new QueryDealsRequest(null, null));

        Assert.Equal(2, forA.Count);
        Assert.All(forA, d => Assert.Equal(a.Id, d.ContactId));
        Assert.Equal(3, all.Count);
    }
}
