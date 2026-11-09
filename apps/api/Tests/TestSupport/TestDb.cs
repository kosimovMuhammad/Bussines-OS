using BusinessOS.Infrastructure.Data;
using BusinessOS.Infrastructure.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BusinessOS.Tests.TestSupport;

// SQLite in-memory backing a real DataContext - reuses actual tenant-filter/camelCase
// mapping behavior instead of a hand-rolled fake IAppDbContext (see Phase 1 plan notes).
public sealed class TestDb : IDisposable
{
    private readonly SqliteConnection connection;

    public DataContext Context { get; }

    private DbContextOptions<DataContext>? options;

    // A second, independent context on the same in-memory database: another user / request. Dispose it yourself.
    public DataContext OpenSecondContext() => new(options!, TenantContext);

    public CurrentTenantContext TenantContext { get; }

    // For tests of the backfill migration: a database as it was BEFORE MakeConversationIdRequired, i.e. with
    // communications that have no conversation. SQLite cannot relax a NOT NULL column, so the table is
    // rebuilt without constraints (the backfill SQL does not depend on them).
    public static TestDb WithLegacyCommunications()
    {
        var db = new TestDb();
        db.Context.Database.ExecuteSqlRaw("ALTER TABLE communications RENAME TO communications_old");
        db.Context.Database.ExecuteSqlRaw("CREATE TABLE communications AS SELECT * FROM communications_old WHERE 0");
        db.Context.Database.ExecuteSqlRaw("DROP TABLE communications_old");
        return db;
    }

    public TestDb(params IInterceptor[] interceptors)
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var builder = new DbContextOptionsBuilder<DataContext>().UseSqlite(connection);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        options = builder.Options;

        TenantContext = new CurrentTenantContext();
        Context = new DataContext(builder.Options, TenantContext);
        Context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Context.Dispose();
        connection.Dispose();
    }
}
