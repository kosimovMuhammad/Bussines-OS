using BusinessOS.Application.Abstraction;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Tests.TestSupport;

// Test stand-in for NpgsqlUniqueViolationDetector: the suite runs on SQLite, whose UNIQUE failure is
// SQLITE_CONSTRAINT (19) with extended code SQLITE_CONSTRAINT_UNIQUE (2067) / _PRIMARYKEY (1555).
public class SqliteUniqueViolationDetector : IUniqueViolationDetector
{
    public bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 19, SqliteExtendedErrorCode: 2067 or 1555 })
            {
                return true;
            }
        }

        return false;
    }
}
