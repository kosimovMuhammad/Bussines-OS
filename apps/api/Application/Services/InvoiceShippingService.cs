using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Sends an invoice's goods out of a warehouse (a sale): every catalogue row becomes a stock-out movement of
/// the chosen branch, all or nothing. An invoice ships once; free-text services take no stock.
/// </summary>
public class InvoiceShippingService(IAppDbContext db, IInventoryService inventory)
{
    public async Task<ShipInvoiceResultDto> ShipAsync(string companyId, string? actorUserId, string invoiceId, ShipInvoiceRequest request, CancellationToken ct = default)
    {
        var invoice = await db.Invoices.Include(i => i.Items).ThenInclude(l => l.Product)
            .SingleOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new NotFoundException("Invoice not found");

        if (invoice.ShippedAt is not null)
            throw new CodedAppException("already_shipped", "The goods of this invoice have already left the warehouse", 409);
        if (invoice.Status == InvoiceStatus.Cancelled)
            throw new CodedAppException("invoice_cancelled", "A cancelled invoice cannot be shipped", 409);

        // one movement per product, even when it is on several rows
        var goods = invoice.Items
            .Where(l => l.ProductId is not null)
            .GroupBy(l => l.ProductId!)
            .Select(g => (ProductId: g.Key, Name: g.First().Name, Quantity: g.Sum(l => l.Quantity)))
            .ToList();
        if (goods.Count == 0)
            throw new CodedAppException("nothing_to_ship", "The invoice has no catalogue goods to ship");

        var fractional = goods.FirstOrDefault(g => g.Quantity != decimal.Truncate(g.Quantity));
        if (fractional.ProductId is not null)
            throw new CodedAppException("fractional_quantity", $"Stock is counted in whole units: {fractional.Name} has {fractional.Quantity}");

        var lines = new List<ShippedLineDto>(goods.Count);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var g in goods)
        {
            var stock = await inventory.AdjustStockAsync(companyId, g.ProductId, request.BranchId, InventoryMovementDirection.Out,
                (int)g.Quantity, "sale", invoice.InvoiceNumber, actorUserId, ct);
            lines.Add(new ShippedLineDto(g.ProductId, g.Name, (int)g.Quantity, stock.Quantity));
        }

        invoice.ShippedAt = DateTime.UtcNow;
        invoice.ShippedFromBranchId = request.BranchId;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new ShipInvoiceResultDto(invoice.Id, invoice.ShippedAt.Value, request.BranchId, lines);
    }
}
