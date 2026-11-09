using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Application.Services;

// Turns the version a client sent back ("I edited the copy with this rowVersion") into the entity's
// original concurrency value, so SaveChanges refuses to overwrite a newer one (409, record_modified).
// No version sent = old behaviour (only races inside the request itself are caught).
internal static class ConcurrencyGuard
{
    public static void Expect<T>(IAppDbContext db, T entity, string? rowVersion) where T : class, IVersioned
    {
        if (string.IsNullOrWhiteSpace(rowVersion))
        {
            return;
        }

        if (!Guid.TryParse(rowVersion, out var expected))
        {
            throw new ValidationAppException(["rowVersion is not a valid version"]);
        }

        db.ChangeTracker.Entries<T>().Single(e => ReferenceEquals(e.Entity, entity)).Property(x => x.RowVersion).OriginalValue = expected;
    }
}
