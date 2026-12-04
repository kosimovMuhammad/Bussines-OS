using System.Text.RegularExpressions;
using Npgsql;

namespace BusinessOS.Infrastructure.Data;

// Hosting platforms (Render, Heroku, Railway) hand out the database as a URL
// ("postgresql://user:password@host:5432/db?sslmode=require"), while Npgsql wants key=value pairs.
// A URL is converted; anything else is passed through unchanged.
public static partial class PostgresConnectionString
{
    // DATABASE_SCHEMA puts every table into its own Postgres schema, so a database that already
    // holds another app's tables in "public" can be reused without touching them. "public" stays
    // on the search path only so extensions installed there (pg_trgm) are still found.
    public static string? ValidateSchema(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema)) return null;
        schema = schema.Trim();
        return SchemaName().IsMatch(schema)
            ? schema
            : throw new InvalidOperationException("DATABASE_SCHEMA must be lowercase letters, digits or _ and start with a letter or _");
    }

    public static string Normalize(string value, string? schema = null)
    {
        var connectionString = ToKeyValue(value);
        schema = ValidateSchema(schema);
        if (schema is null) return connectionString;
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = $"{schema},public" };
        // Neon's pooled endpoint ("ep-x-pooler.region.aws.neon.tech") runs PgBouncer in transaction mode:
        // it drops the search_path start-up option and does not keep SET between transactions, so tables
        // would land in "public". The same endpoint without "-pooler" is a direct connection.
        if (builder.Host is { } host && host.EndsWith(".neon.tech", StringComparison.OrdinalIgnoreCase))
        {
            builder.Host = NeonPooler().Replace(host, "$1");
        }
        return builder.ConnectionString;
    }

    [GeneratedRegex(@"^([^.]+)-pooler(?=\.)", RegexOptions.IgnoreCase)]
    private static partial Regex NeonPooler();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex SchemaName();

    private static string ToKeyValue(string value)
    {
        if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var uri = new Uri(value);
        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
            // managed databases require TLS; their certificates are signed by public CAs
            SslMode = SslMode.Require,
        };

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("sslmode", StringComparison.OrdinalIgnoreCase)
                && Enum.TryParse<SslMode>(Uri.UnescapeDataString(kv[1]).Replace("-", ""), true, out var mode))
            {
                builder.SslMode = mode;
            }
        }

        return builder.ConnectionString;
    }
}
