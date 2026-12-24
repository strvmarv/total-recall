// Metadata lookups, the vector type on a new database, and what status says about the server (#270).
// Tests marked [PgFact] are skipped without TOTAL_RECALL_TEST_PG_CONN.

using TotalRecall.Server;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

[Trait("Category", "EndToEnd")]
public sealed class PostgresLookupTests
{
    [Theory]
    [InlineData("Host=db.example;Port=6543;Database=recall;Username=alice;Password=s3cret", "db.example:6543/recall")]
    [InlineData("Host=db.example;Username=alice;Password=s3cret", "db.example:5432/(default)")]
    public void Location_NamesServerAndDatabaseOnly(string connectionString, string expected)
    {
        Assert.Equal(expected, ServerComposition.PostgresLocation(connectionString));
    }
}
