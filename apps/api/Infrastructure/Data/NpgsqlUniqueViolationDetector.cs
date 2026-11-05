using BusinessOS.Application.Abstraction;
using Npgsql;

namespace BusinessOS.Infrastructure.Data;

public class NpgsqlUniqueViolationDetector : IUniqueViolationDetector
{
    // https://www.postgresql.org/docs/current/errcodes-appendix.html - unique_violation
    public const string UniqueViolationSqlState = PostgresErrorCodes.UniqueViolation;

    public bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: UniqueViolationSqlState })
            {
                return true;
            }
        }

        return false;
    }
}
