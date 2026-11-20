using FluentValidation;

namespace BusinessOS.Application.ViewModels.Contacts;

public record CreateClientCompanyRequest(
    string Name,
    string? TaxId = null,
    string? Phone = null,
    string? Email = null,
    string? Address = null,
    string? Industry = null,
    string? Notes = null,
    string? OwnerId = null);

public record UpdateClientCompanyRequest(
    string? Name,
    string? TaxId = null,
    string? Phone = null,
    string? Email = null,
    string? Address = null,
    string? Industry = null,
    string? Notes = null,
    string? OwnerId = null);

public record QueryClientCompaniesRequest(string? Search, bool IncludeArchived = false, int Page = 1, int Limit = 20);

/// <param name="Debt">invoices of its people not paid yet (sent / overdue / draft), minus what was paid on them</param>
/// <param name="Overdue">the part of the debt past its due date</param>
public record ClientCompanyDto(
    string Id,
    string Name,
    string? TaxId,
    string? Phone,
    string? Email,
    string? Address,
    string? Industry,
    string? Notes,
    string? OwnerId,
    string? OwnerName,
    int ContactCount,
    int OpenDeals,
    decimal OpenDealsValue,
    decimal WonValue,
    decimal Debt,
    decimal Overdue,
    bool IsArchived,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record ClientCompanyContactDto(string Id, string FirstName, string? LastName, string? Position, string? Phone, string? Email);

public record ClientCompanyDealDto(string Id, string Title, string? StageName, string? StageType, decimal Value, string Currency, string ContactId);

public record ClientCompanyInvoiceDto(string Id, string InvoiceNumber, string Status, decimal Amount, decimal Paid, string Currency, DateTime DueDate, string ContactId);

public record ClientCompanyDetailDto(
    ClientCompanyDto Company,
    IReadOnlyList<ClientCompanyContactDto> Contacts,
    IReadOnlyList<ClientCompanyDealDto> Deals,
    IReadOnlyList<ClientCompanyInvoiceDto> Invoices);

public record LinkContactRequest(string ContactId);

/// <param name="Created">client companies made from contacts' company names</param>
/// <param name="Linked">contacts attached to a client company</param>
public record ImportClientCompaniesResult(int Created, int Linked);

public class CreateClientCompanyRequestValidator : AbstractValidator<CreateClientCompanyRequest>
{
    public CreateClientCompanyRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.TaxId).MaximumLength(30);
        RuleFor(x => x.Phone).MaximumLength(40);
        RuleFor(x => x.Email).MaximumLength(200).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Address).MaximumLength(400);
        RuleFor(x => x.Industry).MaximumLength(100);
        RuleFor(x => x.Notes).MaximumLength(4000);
    }
}

public class UpdateClientCompanyRequestValidator : AbstractValidator<UpdateClientCompanyRequest>
{
    public UpdateClientCompanyRequestValidator()
    {
        RuleFor(x => x.Name!).NotEmpty().MaximumLength(200).When(x => x.Name is not null);
        RuleFor(x => x.TaxId).MaximumLength(30);
        RuleFor(x => x.Phone).MaximumLength(40);
        RuleFor(x => x.Email).MaximumLength(200).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Address).MaximumLength(400);
        RuleFor(x => x.Industry).MaximumLength(100);
        RuleFor(x => x.Notes).MaximumLength(4000);
    }
}
