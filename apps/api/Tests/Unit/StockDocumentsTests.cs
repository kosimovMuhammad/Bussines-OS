using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Inventory;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// A sale takes the invoice's goods out of a warehouse; transfers move stock between branches.
public class StockDocumentsTests
{
    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User User { get; }
        public Branch Dushanbe { get; }
        public Branch Khujand { get; }
        public Contact Client { get; }
        public Product Cement { get; }
        public Product Rebar { get; }
        public InventoryService Inventory { get; }
        public InvoiceShippingService Shipping { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            User = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, User.Id);
            Dushanbe = Db.Add(new Branch { CompanyId = Company.Id, Name = "Душанбе" });
            Khujand = Db.Add(new Branch { CompanyId = Company.Id, Name = "Хуҷанд" });
            Client = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Нигина" });
            Cement = Db.Add(new Product { CompanyId = Company.Id, Name = "Семент", Sku = "CEM", Price = 65 });
            Rebar = Db.Add(new Product { CompanyId = Company.Id, Name = "Арматура", Sku = "RB", Price = 9800 });
            Inventory = new InventoryService(Db.Context);
            Shipping = new InvoiceShippingService(Db.Context, Inventory);
        }

        public async Task Stock(Product p, Branch? b, int qty) =>
            await Inventory.StockInAsync(Company.Id, User.Id, new StockMovementRequest(p.Id, b?.Id, qty, null, null));

        public int Qty(Product p, Branch? b)
        {
            Db.Context.ChangeTracker.Clear();
            return Db.Context.Inventories.Where(i => i.ProductId == p.Id && i.BranchId == (b == null ? null : b.Id)).Select(i => i.Quantity).SingleOrDefault();
        }

        private int number;

        public Invoice Invoice(params InvoiceLineItem[] items)
        {
            var invoice = new Invoice { CompanyId = Company.Id, ContactId = Client.Id, InvoiceNumber = $"INV-{++number:D4}", Amount = 1, DueDate = DateTime.UtcNow.AddDays(7) };
            foreach (var i in items) invoice.Items.Add(i);
            return Db.Add(invoice);
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Ship_TakesEachProductOnce_SkipsServices_AndMarksTheInvoice()
    {
        using var s = new Sut();
        await s.Stock(s.Cement, s.Dushanbe, 500);
        await s.Stock(s.Rebar, s.Dushanbe, 10);
        var invoice = s.Invoice(
            new InvoiceLineItem { ProductId = s.Cement.Id, Name = "Семент", Quantity = 100, UnitPrice = 65 },
            new InvoiceLineItem { ProductId = s.Cement.Id, Name = "Семент", Quantity = 20, UnitPrice = 60 },
            new InvoiceLineItem { ProductId = s.Rebar.Id, Name = "Арматура", Quantity = 2, UnitPrice = 9800 },
            new InvoiceLineItem { Name = "Расондан", Quantity = 1, UnitPrice = 300 });

        var result = await s.Shipping.ShipAsync(s.Company.Id, s.User.Id, invoice.Id, new ShipInvoiceRequest(s.Dushanbe.Id));

        Assert.Equal(2, result.Lines.Count);
        Assert.Equal(380, result.Lines.Single(l => l.ProductId == s.Cement.Id).Remaining);
        Assert.Equal(380, s.Qty(s.Cement, s.Dushanbe));
        Assert.Equal(8, s.Qty(s.Rebar, s.Dushanbe));
        var saved = s.Db.Context.Invoices.Single(i => i.Id == invoice.Id);
        Assert.NotNull(saved.ShippedAt);
        Assert.Equal(s.Dushanbe.Id, saved.ShippedFromBranchId);
        Assert.Equal(2, s.Db.Context.InventoryMovements.Count(m => m.Reason == "sale" && m.Reference == "INV-0001"));

        var again = await Assert.ThrowsAsync<CodedAppException>(() => s.Shipping.ShipAsync(s.Company.Id, s.User.Id, invoice.Id, new ShipInvoiceRequest(s.Dushanbe.Id)));
        Assert.Equal("already_shipped", again.Code);
    }

    [Fact]
    public async Task Ship_IsAllOrNothing_WhenOneProductIsShort()
    {
        using var s = new Sut();
        await s.Stock(s.Cement, s.Dushanbe, 500);
        await s.Stock(s.Rebar, s.Dushanbe, 1);
        var invoice = s.Invoice(
            new InvoiceLineItem { ProductId = s.Cement.Id, Name = "Семент", Quantity = 100, UnitPrice = 65 },
            new InvoiceLineItem { ProductId = s.Rebar.Id, Name = "Арматура", Quantity = 2, UnitPrice = 9800 });

        await Assert.ThrowsAsync<ConflictException>(() => s.Shipping.ShipAsync(s.Company.Id, s.User.Id, invoice.Id, new ShipInvoiceRequest(s.Dushanbe.Id)));

        Assert.Equal(500, s.Qty(s.Cement, s.Dushanbe));
        Assert.Null(s.Db.Context.Invoices.Single(i => i.Id == invoice.Id).ShippedAt);
    }

    [Fact]
    public async Task Ship_RefusesServicesOnly_AndFractionalQuantities()
    {
        using var s = new Sut();
        var services = s.Invoice(new InvoiceLineItem { Name = "Монтаж", Quantity = 1, UnitPrice = 400 });
        Assert.Equal("nothing_to_ship", (await Assert.ThrowsAsync<CodedAppException>(() =>
            s.Shipping.ShipAsync(s.Company.Id, s.User.Id, services.Id, new ShipInvoiceRequest(null)))).Code);

        await s.Stock(s.Cement, null, 10);
        var half = s.Invoice(new InvoiceLineItem { ProductId = s.Cement.Id, Name = "Семент", Quantity = 1.5m, UnitPrice = 65 });
        Assert.Equal("fractional_quantity", (await Assert.ThrowsAsync<CodedAppException>(() =>
            s.Shipping.ShipAsync(s.Company.Id, s.User.Id, half.Id, new ShipInvoiceRequest(null)))).Code);
    }

    [Fact]
    public async Task Transfer_MovesStockBetweenBranches_AsAPair()
    {
        using var s = new Sut();
        await s.Stock(s.Cement, s.Dushanbe, 100);

        var target = await s.Inventory.TransferAsync(s.Company.Id, s.User.Id, new TransferStockRequest(s.Cement.Id, s.Dushanbe.Id, s.Khujand.Id, 30, "Барои мағозаи Хуҷанд"));

        Assert.Equal(30, target.Quantity);
        Assert.Equal(70, s.Qty(s.Cement, s.Dushanbe));
        Assert.Equal(30, s.Qty(s.Cement, s.Khujand));
        var legs = s.Db.Context.InventoryMovements.Where(m => m.Reference == "Барои мағозаи Хуҷанд").Select(m => m.Reason).ToList();
        Assert.Equal(["transfer_in", "transfer_out"], legs.Order());
    }

    [Fact]
    public async Task Transfer_WithTooLittleStock_ChangesNothing()
    {
        using var s = new Sut();
        await s.Stock(s.Cement, s.Dushanbe, 5);

        await Assert.ThrowsAsync<ConflictException>(() =>
            s.Inventory.TransferAsync(s.Company.Id, s.User.Id, new TransferStockRequest(s.Cement.Id, s.Dushanbe.Id, s.Khujand.Id, 30, null)));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            s.Inventory.TransferAsync(s.Company.Id, s.User.Id, new TransferStockRequest(s.Cement.Id, s.Dushanbe.Id, s.Dushanbe.Id, 1, null)));

        Assert.Equal(5, s.Qty(s.Cement, s.Dushanbe));
        Assert.Equal(0, s.Qty(s.Cement, s.Khujand));
    }
}
