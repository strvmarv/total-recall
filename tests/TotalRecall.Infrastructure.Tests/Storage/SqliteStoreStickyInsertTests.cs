// The Sticky insert option (#294): a pin written by the insert itself.

using System;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Storage;

public sealed class SqliteStoreStickyInsertTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StickyInsert_PinsAHotEntry_AndIsIgnoredOutsideHot(bool withEmbedding)
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        string Add(Tier tier, string content)
        {
            var opts = new InsertEntryOpts(content, Sticky: true);
            return withEmbedding
                ? store.InsertWithEmbedding(tier, ContentType.Memory, opts, new float[384])
                : store.Insert(tier, ContentType.Memory, opts);
        }

        var hot = Add(Tier.Hot, "pin");
        var warm = Add(Tier.Warm, "not a pin");

        Assert.True(store.IsSticky(ContentType.Memory, hot));
        Assert.NotNull(store.Get(Tier.Warm, ContentType.Memory, warm));
    }
}
