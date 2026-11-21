using BusinessOS.Domain.Enums;
using BusinessOS.Application.ViewModels.Sales;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Invoicing;

/// <param name="Items">goods/services rows; when given, Amount is their total and the sent Amount is ignored</param>
public record CreateInvoiceRequest(string? DealId, string ContactId, decimal Amount, string? Currency, DateTime DueDate, string? Notes, IReadOnlyList<LineItemInput>? Items = null);

/// <param name="Items">null keeps the rows; a list (even empty) replaces them</param>
public record UpdateInvoiceRequest(string? DealId, string? ContactId, decimal? Amount, string? Currency, DateTime? DueDate, string? Notes, string? RowVersion = null, IReadOnlyList<LineItemInput>? Items = null);

public record UpdateInvoiceStatusRequest(InvoiceStatus Status);

/// <param name="Search">invoice number or client name (contains, case-insensitive)</param>
public record QueryInvoicesRequest(InvoiceStatus? Status, string? ContactId, string? DealId, int Page = 1, int Limit = 20, string? Search = null);

/// <summary>Finance page header: what is owed, what is late, what came in, plus counts per status and paid money per month.</summary>
public record InvoiceSummaryDto(
    string Currency,
    decimal OutstandingAmount,
    int OutstandingCount,
    decimal OverdueAmount,
    int OverdueCount,
    decimal PaidThisMonth,
    int TotalCount,
    IReadOnlyDictionary<string, int> CountByStatus,
    IReadOnlyList<InvoiceMonthDto> ByMonth);

/// <param name="Month">first day of the month (UTC)</param>
public record InvoiceMonthDto(DateTime Month, decimal Paid);

public record CreatePaymentRequest(decimal Amount, PaymentMethod Method, DateTime? PaidAt, string? Notes);

public record InvoiceDto(
    string Id,
    string CompanyId,
    string? DealId,
    string ContactId,
    string ContactName,
    string InvoiceNumber,
    decimal Amount,
    string Currency,
    string Status,
    DateTime IssueDate,
    DateTime DueDate,
    string? Notes,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? RowVersion = null);

public record PaymentDto(string Id, string InvoiceId, decimal Amount, string Method, DateTime PaidAt, string? Notes);

public record InvoiceContactSummaryDto(string Id, string FirstName, string? LastName);

public record InvoiceDetailDto(
    string Id,
    string CompanyId,
    string? DealId,
    string ContactId,
    string ContactName,
    string InvoiceNumber,
    decimal Amount,
    string Currency,
    string Status,
    DateTime IssueDate,
    DateTime DueDate,
    string? Notes,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<PaymentDto> Payments,
    InvoiceContactSummaryDto Contact,
    string? RowVersion = null,
    IReadOnlyList<LineItemDto>? Items = null,
    LineTotalsDto? Totals = null,
    DateTime? ShippedAt = null,
    string? ShippedFromBranchId = null,
    string? ShippedFromBranchName = null)
    : InvoiceDto(Id, CompanyId, DealId, ContactId, ContactName, InvoiceNumber, Amount, Currency, Status, IssueDate, DueDate, Notes, CreatedAt, UpdatedAt, RowVersion);

public class CreateInvoiceRequestValidator : AbstractValidator<CreateInvoiceRequest>
{
    public CreateInvoiceRequestValidator()
    {
        RuleFor(x => x.ContactId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Items!.Count).LessThanOrEqualTo(200).When(x => x.Items is not null);
        RuleForEach(x => x.Items).SetValidator(new LineItemInputValidator());
    }
}

public class UpdateInvoiceRequestValidator : AbstractValidator<UpdateInvoiceRequest>
{
    public UpdateInvoiceRequestValidator()
    {
        RuleFor(x => x.Amount!.Value).GreaterThanOrEqualTo(0).When(x => x.Amount is not null);
        RuleFor(x => x.Items!.Count).LessThanOrEqualTo(200).When(x => x.Items is not null);
        RuleForEach(x => x.Items).SetValidator(new LineItemInputValidator());
    }
}

public class UpdateInvoiceStatusRequestValidator : AbstractValidator<UpdateInvoiceStatusRequest>
{
    public UpdateInvoiceStatusRequestValidator()
    {
        RuleFor(x => x.Status).IsInEnum();
    }
}

public class CreatePaymentRequestValidator : AbstractValidator<CreatePaymentRequest>
{
    public CreatePaymentRequestValidator()
    {
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Method).IsInEnum();
    }
}
