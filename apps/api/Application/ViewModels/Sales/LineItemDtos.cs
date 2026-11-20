using FluentValidation;

namespace BusinessOS.Application.ViewModels.Sales;

/// <summary>A row as the client sends it. ProductId links a catalogue product (its name and price are the
/// defaults); without it, Name is required (a free-text service such as delivery).</summary>
public record LineItemInput(
    string? ProductId,
    string? Name,
    decimal Quantity,
    decimal? UnitPrice,
    decimal DiscountPercent = 0,
    decimal TaxPercent = 0,
    string? Unit = null);

/// <param name="Net">after discount, before tax</param>
public record LineItemDto(
    string Id,
    string? ProductId,
    string Name,
    string? Sku,
    decimal Quantity,
    string? Unit,
    decimal UnitPrice,
    decimal DiscountPercent,
    decimal TaxPercent,
    decimal Net,
    decimal Tax,
    decimal Total);

/// <summary>Gross = sum of quantity x price; Net = Gross - Discount; Total = Net + Tax.</summary>
public record LineTotalsDto(decimal Gross, decimal Discount, decimal Net, decimal Tax, decimal Total);

public record DealProductsDto(IReadOnlyList<LineItemDto> Rows, LineTotalsDto Totals, string Currency);

public record ReplaceDealProductsRequest(IReadOnlyList<LineItemInput> Rows);

public record CreateInvoiceFromDealRequest(DateTime? DueDate, string? Notes);

/// <param name="BranchId">the warehouse the goods leave; null = the company-wide stock</param>
public record ShipInvoiceRequest(string? BranchId);

/// <param name="Remaining">stock left in that warehouse after the sale</param>
public record ShippedLineDto(string ProductId, string Name, int Quantity, int Remaining);

public record ShipInvoiceResultDto(string InvoiceId, DateTime ShippedAt, string? BranchId, IReadOnlyList<ShippedLineDto> Lines);

public class LineItemInputValidator : AbstractValidator<LineItemInput>
{
    public LineItemInputValidator()
    {
        RuleFor(x => x.Name).NotEmpty().When(x => string.IsNullOrWhiteSpace(x.ProductId))
            .WithMessage("Name is required for a row without a product");
        RuleFor(x => x.Name).MaximumLength(300);
        RuleFor(x => x.Unit).MaximumLength(20);
        RuleFor(x => x.Quantity).GreaterThan(0).LessThanOrEqualTo(1_000_000_000);
        RuleFor(x => x.UnitPrice!.Value).GreaterThanOrEqualTo(0).When(x => x.UnitPrice is not null);
        RuleFor(x => x.DiscountPercent).InclusiveBetween(0, 100);
        RuleFor(x => x.TaxPercent).InclusiveBetween(0, 100);
    }
}

public class ReplaceDealProductsRequestValidator : AbstractValidator<ReplaceDealProductsRequest>
{
    public ReplaceDealProductsRequestValidator()
    {
        RuleFor(x => x.Rows).NotNull();
        RuleFor(x => x.Rows.Count).LessThanOrEqualTo(200).When(x => x.Rows is not null);
        RuleForEach(x => x.Rows).SetValidator(new LineItemInputValidator());
    }
}
