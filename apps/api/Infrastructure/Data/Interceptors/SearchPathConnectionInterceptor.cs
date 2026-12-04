using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BusinessOS.Infrastructure.Data.Interceptors;

// Sets search_path on every opened connection when DATABASE_SCHEMA is used. The "Search Path"
// connection-string option alone is not enough on some hosts (a role or database default wins),
// and unqualified CREATE TABLE statements then land in "public".
public sealed class SearchPathConnectionInterceptor(string schema) : DbConnectionInterceptor
{
    // schema is validated by PostgresConnectionString.ValidateSchema to [a-z0-9_]
    private readonly string _sql = $"SET search_path TO \"{schema}\", public";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = _sql;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
