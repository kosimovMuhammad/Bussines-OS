using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>Money maths and input mapping shared by deal product rows and invoice line items.</summary>
public static class LineItems
{
    public static decimal Money(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    public static (decimal Gross, decimal Discount, decimal Net, decimal Tax, decimal Total) Row(LineItemBase r)
    {
        var gross = Money(r.Quantity * r.UnitPrice);
        var discount = Money(gross * r.DiscountPercent / 100m);
        var net = gross - discount;
        var tax = Money(net * r.TaxPercent / 100m);
        return (gross, discount, net, tax, net + tax);
    }

    public static LineTotalsDto Totals(IEnumerable<LineItemBase> rows)
    {
        decimal gross = 0, discount = 0, net = 0, tax = 0;
        foreach (var r in rows)
        {
            var t = Row(r);
            gross += t.Gross;
            discount += t.Discount;
            net += t.Net;
            tax += t.Tax;
        }
        return new LineTotalsDto(gross, discount, net, tax, net + tax);
    }

    public static LineItemDto ToDto(LineItemBase r)
    {
        var t = Row(r);
        return new LineItemDto(r.Id, r.ProductId, r.Name, r.Product?.Sku, r.Quantity, r.Unit, r.UnitPrice,
            r.DiscountPercent, r.TaxPercent, t.Net, t.Tax, t.Total);
    }

    /// <summary>
    /// Builds rows from client input. Products are looked up in this company only; a missing one is a 404.
    /// Name and price default to the catalogue values, so the client may send just a product and a quantity.
    /// </summary>
    public static async Task<List<T>> BuildAsync<T>(IAppDbContext db, string companyId, IReadOnlyList<LineItemInput> input,
        CancellationToken ct) where T : LineItemBase, new()
    {
        var ids = input.Where(i => !string.IsNullOrWhiteSpace(i.ProductId)).Select(i => i.ProductId!).Distinct().ToList();
        var products = ids.Count == 0
            ? new Dictionary<string, Product>()
            : await db.Products.Where(p => p.CompanyId == companyId && ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        var rows = new List<T>(input.Count);
        for (var i = 0; i < input.Count; i++)
        {
            var src = input[i];
            Product? product = null;
            if (!string.IsNullOrWhiteSpace(src.ProductId) && !products.TryGetValue(src.ProductId, out product))
                throw new NotFoundException("Product not found");

            rows.Add(new T
            {
                ProductId = product?.Id,
                Product = product,
                Name = (string.IsNullOrWhiteSpace(src.Name) ? product?.Name : src.Name.Trim()) ?? string.Empty,
                Quantity = src.Quantity,
                Unit = src.Unit ?? product?.Unit.ToString(),
                UnitPrice = src.UnitPrice ?? product?.Price ?? 0,
                DiscountPercent = src.DiscountPercent,
                TaxPercent = src.TaxPercent,
                SortOrder = i,
            });
        }
        return rows;
    }

    /// <summary>Copies a row (e.g. a deal row into a new invoice), keeping the sold name and price.</summary>
    public static T CopyTo<T>(LineItemBase r) where T : LineItemBase, new() => new()
    {
        ProductId = r.ProductId,
        Product = r.Product,
        Name = r.Name,
        Quantity = r.Quantity,
        Unit = r.Unit,
        UnitPrice = r.UnitPrice,
        DiscountPercent = r.DiscountPercent,
        TaxPercent = r.TaxPercent,
        SortOrder = r.SortOrder,
    };
}
