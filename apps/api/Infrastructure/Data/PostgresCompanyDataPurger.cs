using BusinessOS.Application.Abstraction;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BusinessOS.Infrastructure.Data;

// Some foreign keys between a company's own tables are RESTRICT (a contact with deals, a product in a
// purchase order), so deleting the company row alone fails. Every table with a "companyId" column is
// emptied for that company, each inside a savepoint; a table blocked by another one is retried in the
// next pass once the blocker is gone. Rows without "companyId" go with their parents through CASCADE.
public class PostgresCompanyDataPurger(IAppDbContext db) : ICompanyDataPurger
{
    private const int MaxPasses = 10;

    public async Task PurgeAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var pending = await db.Database.SqlQueryRaw<string>(
                    "SELECT table_name::text AS \"Value\" FROM information_schema.columns " +
                    "WHERE table_schema = current_schema() AND column_name = 'companyId' AND table_name <> 'companies'")
                .ToListAsync(cancellationToken);

            for (var pass = 0; pass < MaxPasses && pending.Count > 0; pass++)
            {
                var blocked = new List<string>();
                foreach (var table in pending)
                {
                    await transaction.CreateSavepointAsync("purge", cancellationToken);
                    try
                    {
                        // table names come from the catalog, not from input
#pragma warning disable EF1002
                        await db.Database.ExecuteSqlRawAsync(
                            $"DELETE FROM \"{table.Replace("\"", "\"\"")}\" WHERE \"companyId\" = {{0}}", [companyId], cancellationToken);
#pragma warning restore EF1002
                        await transaction.ReleaseSavepointAsync("purge", cancellationToken);
                    }
                    catch (PostgresException ex) when (ex.SqlState.StartsWith("23", StringComparison.Ordinal))
                    {
                        await transaction.RollbackToSavepointAsync("purge", cancellationToken);
                        blocked.Add(table);
                    }
                }

                if (blocked.Count == pending.Count)
                {
                    break;
                }
                pending = blocked;
            }

            // Fails (and rolls everything back) if something still references the company.
            await db.Database.ExecuteSqlRawAsync("DELETE FROM companies WHERE id = {0}", [companyId], cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }
}
