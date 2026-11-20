namespace BusinessOS.Domain.Entities;

// One goods/services row of a deal or an invoice. Child rows with no CompanyId of their own (same shape
// as PurchaseOrderLineItem): reachable, and tenant-scoped, only through their parent. The product link is
// optional so a free-text service ("Delivery", "Installation") can be sold too; Name/UnitPrice are copied
// at the time of sale so later price changes in the catalogue don't rewrite old deals and invoices.
public abstract class LineItemBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string? ProductId { get; set; }
    public Product? Product { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Quantity { get; set; } = 1;
    public string? Unit { get; set; }
    public decimal UnitPrice { get; set; }
    /// <summary>0..100</summary>
    public decimal DiscountPercent { get; set; }
    /// <summary>0..100, e.g. 15 for VAT in Tajikistan when the seller is a VAT payer</summary>
    public decimal TaxPercent { get; set; }
    public int SortOrder { get; set; }
}

public class DealProductRow : LineItemBase
{
    public string DealId { get; set; } = string.Empty;
    public Deal Deal { get; set; } = null!;
}

public class InvoiceLineItem : LineItemBase
{
    public string InvoiceId { get; set; } = string.Empty;
    public Invoice Invoice { get; set; } = null!;
}
