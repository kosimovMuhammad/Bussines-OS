namespace BusinessOS.Domain.Interfaces;

// Optimistic concurrency token. DataContext gives it a fresh value on every insert/update and treats it
// as a concurrency token, so a save based on a stale read fails (DbUpdateConcurrencyException -> HTTP 409).
// A random Guid rather than Postgres xmin so the same code runs on SQLite in the tests.
public interface IVersioned
{
    Guid RowVersion { get; set; }
}
