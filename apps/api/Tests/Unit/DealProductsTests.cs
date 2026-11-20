using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Invoicing;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Goods on a deal, invoice line items, and an invoice made from a deal.
public class DealProductsTests
{
    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public Contact Client { get; }
        public Product Cement { get; }
        public Product Rebar { get; }
        public DealProductsService Products { get; }
        public InvoicingService Invoices { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            var user = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, user.Id);
            Client = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Нигина" });
            Cement = Db.Add(new Product { CompanyId = Company.Id, Name = "Семент М400", Sku = "CEM-400", Price = 65, Unit = ProductUnit.Piece });
            Rebar = Db.Add(new Product { CompanyId = Company.Id, Name = "Арматура 12", Sku = "RB-12", Price = 9800 });
            Products = new DealProductsService(Db.Context);
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            Invoices = new InvoicingService(Db.Context, notifications, NullLogger<InvoicingService>.Instance);
        }

        public Deal Deal(decimal value = 0) =>
            Db.Add(new Deal { CompanyId = Company.Id, ContactId = Client.Id, Title = "Сохтмони мактаб", Value = value });

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public void RowMaths_DiscountBeforeTax_RoundedToDirams()
    {
        var row = new DealProductRow { Quantity = 3, UnitPrice = 33.33m, DiscountPercent = 10, TaxPercent = 15 };
        var t = LineItems.Row(row);
        Assert.Equal(99.99m, t.Gross);
        Assert.Equal(10.00m, t.Discount);
        Assert.Equal(89.99m, t.Net);
        Assert.Equal(13.50m, t.Tax);
        Assert.Equal(103.49m, t.Total);
    }

    [Fact]
    public async Task Replace_UsesCatalogueDefaults_AndSetsDealValue()
    {
        using var s = new Sut();
        var deal = s.Deal(value: 1);

        var result = await s.Products.ReplaceAsync(s.Company.Id, deal.Id, new ReplaceDealProductsRequest([
            new LineItemInput(s.Cement.Id, null, 100, null),
            new LineItemInput(s.Rebar.Id, null, 2, 9500, DiscountPercent: 5),
            new LineItemInput(null, "Расондан", 1, 300),
        ]));

        Assert.Equal(["Семент М400", "Арматура 12", "Расондан"], result.Rows.Select(r => r.Name));
        Assert.Equal(65, result.Rows[0].UnitPrice); // catalogue price
        Assert.Equal("CEM-400", result.Rows[0].Sku);
        Assert.Equal(6500 + 18050 + 300, result.Totals.Total);
        Assert.Equal(950, result.Totals.Discount);

        s.Db.Context.ChangeTracker.Clear();
        var saved = s.Db.Context.Deals.Single(d => d.Id == deal.Id);
        Assert.Equal(24850, saved.Value);

        // replacing again keeps only the new rows
        var again = await s.Products.ReplaceAsync(s.Company.Id, deal.Id, new ReplaceDealProductsRequest([new LineItemInput(s.Cement.Id, null, 1, null)]));
        Assert.Single(again.Rows);
        Assert.Single(s.Db.Context.DealProductRows.Where(r => r.DealId == deal.Id));
    }

    [Fact]
    public async Task Replace_WithAnotherCompanysProduct_IsNotFound()
    {
        using var s = new Sut();
        var deal = s.Deal();
        var other = s.Db.Add(new Company { Name = "Other" });
        var foreign = s.Db.Add(new Product { CompanyId = other.Id, Name = "Чужой", Sku = "X", Price = 1 });

        await Assert.ThrowsAsync<NotFoundException>(() =>
            s.Products.ReplaceAsync(s.Company.Id, deal.Id, new ReplaceDealProductsRequest([new LineItemInput(foreign.Id, null, 1, null)])));
    }

    [Fact]
    public async Task InvoiceFromDeal_CopiesRows_AndLaterDealEditsDoNotChangeIt()
    {
        using var s = new Sut();
        var deal = s.Deal();
        await s.Products.ReplaceAsync(s.Company.Id, deal.Id, new ReplaceDealProductsRequest([
            new LineItemInput(s.Cement.Id, null, 10, null, TaxPercent: 15),
        ]));

        var invoice = await s.Invoices.CreateFromDealAsync(s.Company.Id, deal.Id, new CreateInvoiceFromDealRequest(null, null));
        Assert.Equal(747.50m, invoice.Amount); // 650 + 15%
        Assert.Equal(deal.Id, invoice.DealId);

        await s.Products.ReplaceAsync(s.Company.Id, deal.Id, new ReplaceDealProductsRequest([new LineItemInput(s.Rebar.Id, null, 1, null)]));

        s.Db.Context.ChangeTracker.Clear();
        var detail = await s.Invoices.GetAsync(s.Company.Id, invoice.Id);
        Assert.Equal("Семент М400", Assert.Single(detail.Items!).Name);
        Assert.Equal(747.50m, detail.Totals!.Total);
    }

    [Fact]
    public async Task InvoiceFromDeal_WithoutGoods_UsesDealValue_OrRefusesZero()
    {
        using var s = new Sut();
        var withValue = s.Deal(value: 1200);
        var invoice = await s.Invoices.CreateFromDealAsync(s.Company.Id, withValue.Id, new CreateInvoiceFromDealRequest(null, null));
        Assert.Equal(1200, invoice.Amount);

        var empty = s.Deal(value: 0);
        var ex = await Assert.ThrowsAsync<CodedAppException>(() =>
            s.Invoices.CreateFromDealAsync(s.Company.Id, empty.Id, new CreateInvoiceFromDealRequest(null, null)));
        Assert.Equal("deal_has_no_value", ex.Code);
    }

    [Fact]
    public async Task InvoiceItems_DriveTheAmount_OnCreateAndUpdate()
    {
        using var s = new Sut();
        var created = await s.Invoices.CreateAsync(s.Company.Id, new CreateInvoiceRequest(null, s.Client.Id, 999, null, DateTime.UtcNow.AddDays(7), null,
            [new LineItemInput(s.Cement.Id, null, 2, null)]));
        Assert.Equal(130, created.Amount); // the sent 999 is ignored when rows are given

        s.Db.Context.ChangeTracker.Clear();
        var updated = await s.Invoices.UpdateAsync(s.Company.Id, created.Id, new UpdateInvoiceRequest(null, null, 5, null, null, null,
            Items: [new LineItemInput(null, "Монтаж", 1, 400)]));
        Assert.Equal(400, updated.Amount);

        s.Db.Context.ChangeTracker.Clear();
        // amount alone cannot drift away from the rows
        var amountOnly = await s.Invoices.UpdateAsync(s.Company.Id, created.Id, new UpdateInvoiceRequest(null, null, 5, null, null, null));
        Assert.Equal(400, amountOnly.Amount);
    }
}
