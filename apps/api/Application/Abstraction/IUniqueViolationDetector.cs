namespace BusinessOS.Application.Abstraction;

// Provider-agnostic "did this write fail because a UNIQUE constraint/index was violated?" check, so
// Application code can treat a duplicate insert as a normal outcome (e.g. an inbound webhook
// delivered twice, or two deliveries racing) without referencing Npgsql. PostgreSQL implementation:
// SQLSTATE 23505 (see Infrastructure.Data.NpgsqlUniqueViolationDetector).
public interface IUniqueViolationDetector
{
    // Walks the exception chain (DbUpdateException -> provider exception).
    bool IsUniqueViolation(Exception exception);
}
