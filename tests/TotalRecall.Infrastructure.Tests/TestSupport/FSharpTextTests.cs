using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.TestSupport;

/// <summary>Snapshots compare these texts, so two different Core values must give two different texts (#223).</summary>
public sealed class FSharpTextTests
{
    private static GitSyncRow Row(SyncMerge.RowState state, Tier tier) =>
        new("id", state, null, null, null, null, tier, null, null, null, null, null, null, null, null);

    [Fact]
    public void ARowsStateAndTier_ShowInItsText()
    {
        var active = FSharpText.Record(Row(SyncMerge.RowState.Active, Tier.Warm));

        Assert.Contains("State = Active", active);
        Assert.Contains("LocalTier = Warm", active);
        Assert.NotEqual(active, FSharpText.Record(Row(SyncMerge.RowState.Forgotten, Tier.Warm)));
        Assert.NotEqual(active, FSharpText.Record(Row(SyncMerge.RowState.Active, Tier.Cold)));
    }

    [Fact]
    public void ANull_IsEmptyText() => Assert.Equal("", FSharpText.Of<Tier?>(null));
}
