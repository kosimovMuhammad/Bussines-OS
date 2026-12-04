using BusinessOS.Infrastructure.Data;
using Npgsql;
using Xunit;

namespace BusinessOS.Tests.Unit;

public class PostgresConnectionStringTests
{
    [Fact]
    public void Url_without_schema_is_converted_and_keeps_host()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(
            "postgresql://u:p@ep-cool-1-pooler.us-east-2.aws.neon.tech/db?sslmode=require"));

        Assert.Equal("ep-cool-1-pooler.us-east-2.aws.neon.tech", cs.Host);
        Assert.Null(cs.SearchPath);
        Assert.Equal("db", cs.Database);
    }

    [Fact]
    public void Schema_sets_search_path_and_uses_the_direct_neon_endpoint()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(
            "postgresql://u:p@ep-cool-1-pooler.us-east-2.aws.neon.tech/db?sslmode=require", "app"));

        Assert.Equal("ep-cool-1.us-east-2.aws.neon.tech", cs.Host);
        Assert.Equal("app,public", cs.SearchPath);
    }

    [Fact]
    public void Schema_leaves_other_hosts_alone()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(
            "Host=db-pooler.example.com;Database=db;Username=u;Password=p", "app"));

        Assert.Equal("db-pooler.example.com", cs.Host);
        Assert.Equal("app,public", cs.SearchPath);
    }

    [Theory]
    [InlineData("App")]
    [InlineData("1app")]
    [InlineData("app;drop")]
    public void Invalid_schema_is_rejected(string schema) =>
        Assert.Throws<InvalidOperationException>(() => PostgresConnectionString.ValidateSchema(schema));
}
