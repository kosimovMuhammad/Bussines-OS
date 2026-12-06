namespace BusinessOS.Application.Abstraction;

// Removes every row that belongs to a company, then the company itself, in one transaction.
// Kept apart from CompanyService because it is database-specific SQL.
public interface ICompanyDataPurger
{
    Task PurgeAsync(string companyId, CancellationToken cancellationToken = default);
}
