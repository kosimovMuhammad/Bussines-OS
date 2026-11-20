using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>The goods/services of a deal. Saving rows also sets the deal's value to their total.</summary>
public class DealProductsService(IAppDbContext db)
{
    public async Task<DealProductsDto> GetAsync(string companyId, string dealId, CancellationToken ct = default)
    {
        var deal = await Load(dealId, ct);
        return ToDto(deal);
    }

    public async Task<DealProductsDto> ReplaceAsync(string companyId, string dealId, ReplaceDealProductsRequest request, CancellationToken ct = default)
    {
        var deal = await Load(dealId, ct);
        var rows = await LineItems.BuildAsync<DealProductRow>(db, companyId, request.Rows, ct);

        db.DealProductRows.RemoveRange(deal.ProductRows);
        deal.ProductRows.Clear();
        foreach (var r in rows)
        {
            r.DealId = deal.Id;
            deal.ProductRows.Add(r);
        }

        // with rows the deal is worth exactly what is on it; with none, a hand-typed value stays
        if (rows.Count > 0) deal.Value = LineItems.Totals(rows).Total;
        deal.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return ToDto(deal);
    }

    private async Task<Deal> Load(string dealId, CancellationToken ct) =>
        await db.Deals
            .Include(d => d.ProductRows).ThenInclude(r => r.Product)
            .SingleOrDefaultAsync(d => d.Id == dealId, ct)
        ?? throw new NotFoundException("Deal not found");

    private static DealProductsDto ToDto(Deal deal)
    {
        var rows = deal.ProductRows.OrderBy(r => r.SortOrder).ToList();
        return new DealProductsDto(rows.Select(LineItems.ToDto).ToList(), LineItems.Totals(rows), deal.Currency);
    }
}
