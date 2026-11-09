using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Application.ViewModels.Invoicing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Data;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Deal, Contact and Invoice carry a RowVersion: a save based on a stale read must fail (-> HTTP 409 record_modified).
public class OptimisticConcurrencyTests
{
    private static (TestDb Db, Company Company, Contact Contact) Seed()
    {
        var db = new TestDb();
        var company = new Company { Name = "Acme" };
        var contact = new Contact { CompanyId = company.Id, FirstName = "Anna" };
        db.Context.Companies.Add(company);
        db.Context.Contacts.Add(contact);
        db.Context.SaveChanges();
        return (db, company, contact);
    }

    private static DealsService Deals(DataContext ctx) => new(ctx, null!, new NoopLimitEnforcementService(), null!);

    private static InvoicingService Invoicing(DataContext ctx) => new(ctx, null!, NullLogger<InvoicingService>.Instance);

    private static ContactsService Contacts(DataContext ctx) => new(ctx, null!, new NoopLimitEnforcementService(), null!);

    // ---- the token itself ----

    [Fact]
    public void EveryInsertAndUpdate_GetsANewRowVersion()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        var created = contact.RowVersion;
        Assert.NotEqual(Guid.Empty, created);

        contact.Notes = "changed";
        db.Context.SaveChanges();

        Assert.NotEqual(created, contact.RowVersion);
    }

    [Fact]
    public void AnUnchangedEntity_KeepsItsRowVersion()
    {
        var (db, _, contact) = Seed();
        using var _ = db;
        var before = contact.RowVersion;

        db.Context.SaveChanges();

        Assert.Equal(before, contact.RowVersion);
    }

    [Fact]
    public void TwoContextsEditingTheSameRow_SecondSaveFails()
    {
        var (db, _, contact) = Seed();
        using var _ = db;
        using var other = db.OpenSecondContext();

        var mine = db.Context.Contacts.Single(c => c.Id == contact.Id);
        var theirs = other.Contacts.Single(c => c.Id == contact.Id);
        mine.Notes = "mine";
        theirs.Notes = "theirs";
        db.Context.SaveChanges();

        Assert.Throws<DbUpdateConcurrencyException>(() => other.SaveChanges());
        db.Context.ChangeTracker.Clear();
        Assert.Equal("mine", db.Context.Contacts.Single(c => c.Id == contact.Id).Notes);
    }

    // ---- through the services, with the version the client sends back ----

    [Fact]
    public async Task Contact_UpdateWithTheCurrentVersion_Succeeds_AndReturnsANewVersion()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        var service = Contacts(db.Context);
        var loaded = await service.GetAsync(company.Id, contact.Id);

        var updated = await service.UpdateAsync(company.Id, contact.Id, Patch(loaded.RowVersion, "first"), Role.Owner);

        Assert.Equal("first", updated.Notes);
        Assert.NotEqual(loaded.RowVersion, updated.RowVersion);
    }

    [Fact]
    public async Task Contact_UpdateWithAStaleVersion_IsRejected_AndNothingIsOverwritten()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        var loaded = await Contacts(db.Context).GetAsync(company.Id, contact.Id);
        using var other = db.OpenSecondContext();
        await Contacts(other).UpdateAsync(company.Id, contact.Id, Patch(loaded.RowVersion, "someone else"), Role.Owner); // wins

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Contacts(db.Context).UpdateAsync(company.Id, contact.Id, Patch(loaded.RowVersion, "stale write"), Role.Owner));

        db.Context.ChangeTracker.Clear();
        Assert.Equal("someone else", db.Context.Contacts.Single(c => c.Id == contact.Id).Notes);
    }

    [Fact]
    public async Task Contact_UpdateWithoutAVersion_StillWorks_ForOlderClients()
    {
        var (db, company, contact) = Seed();
        using var _ = db;

        var updated = await Contacts(db.Context).UpdateAsync(company.Id, contact.Id, Patch(null, "legacy client"), Role.Owner);

        Assert.Equal("legacy client", updated.Notes);
    }

    [Fact]
    public async Task AMalformedVersion_IsAValidationError_NotAServerError()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            Contacts(db.Context).UpdateAsync(company.Id, contact.Id, Patch("not-a-guid", "x"), Role.Owner));
    }

    [Fact]
    public async Task Deal_StaleUpdateIsRejected_AndMoveWithAStaleVersionToo()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        var pipeline = DefaultPipeline.Create(company.Id);
        db.Context.Pipelines.Add(pipeline);
        var deal = new Deal { CompanyId = company.Id, ContactId = contact.Id, Title = "D", PipelineId = pipeline.Id, StageId = pipeline.Stages.First().Id };
        db.Context.Deals.Add(deal);
        db.Context.SaveChanges();
        var service = Deals(db.Context);
        var loaded = await service.GetAsync(company.Id, deal.Id);
        using var other = db.OpenSecondContext();
        await Deals(other).UpdateAsync(company.Id, deal.Id, new UpdateDealRequest(null, "Renamed by someone", null, null, null, null, null, loaded.RowVersion));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            service.UpdateAsync(company.Id, deal.Id, new UpdateDealRequest(null, "My title", null, null, null, null, null, loaded.RowVersion)));

        db.Context.ChangeTracker.Clear();
        var won = pipeline.Stages.Single(s => s.Type == PipelineStageType.Won);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Deals(db.Context).MoveAsync(company.Id, deal.Id, new MoveDealRequest(won.Id, null, loaded.RowVersion)));
        db.Context.ChangeTracker.Clear();
        Assert.Equal("Renamed by someone", db.Context.Deals.Single(d => d.Id == deal.Id).Title);
    }

    [Fact]
    public async Task Invoice_StaleUpdateIsRejected()
    {
        var (db, company, contact) = Seed();
        using var _ = db;
        var invoice = new Invoice { CompanyId = company.Id, ContactId = contact.Id, InvoiceNumber = "INV-1", Amount = 10, DueDate = DateTime.UtcNow.AddDays(5) };
        db.Context.Invoices.Add(invoice);
        db.Context.SaveChanges();
        var service = Invoicing(db.Context);
        var loaded = await service.GetAsync(company.Id, invoice.Id);
        using var other = db.OpenSecondContext();
        await Invoicing(other).UpdateAsync(company.Id, invoice.Id, new UpdateInvoiceRequest(null, null, 99, null, null, null, loaded.RowVersion));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            service.UpdateAsync(company.Id, invoice.Id, new UpdateInvoiceRequest(null, null, 5, null, null, null, loaded.RowVersion)));

        db.Context.ChangeTracker.Clear();
        Assert.Equal(99, db.Context.Invoices.Single(i => i.Id == invoice.Id).Amount);
    }

    private static UpdateContactRequest Patch(string? version, string notes) =>
        new(null, null, null, null, null, null, notes, null, null, null, version);

    [Fact]
    public async Task TheMiddleware_AnswersAConcurrencyFailureWith409AndTheRecordModifiedCode()
    {
        var middleware = new BusinessOS.WebApi.Middleware.ExceptionHandlingMiddleware(
            _ => throw new DbUpdateConcurrencyException("stale"),
            NullLogger<BusinessOS.WebApi.Middleware.ExceptionHandlingMiddleware>.Instance);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Equal(409, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var json = System.Text.Json.JsonDocument.Parse(context.Response.Body);
        Assert.Equal("record_modified", json.RootElement.GetProperty("message").GetProperty("code").GetString());
    }
}
