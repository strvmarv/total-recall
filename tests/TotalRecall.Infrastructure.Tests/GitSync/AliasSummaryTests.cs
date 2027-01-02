using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>What a cycle reports when duplicates are merged over more than one attempt (#424).</summary>
public sealed class AliasSummaryTests
{
    private static ApplySummary Apply(HeldEntry[]? held = null, string[]? closed = null) =>
        new(0, 0, 0, 0, 0, true, "head", true, [], [], [], [], [], [], [], held ?? [], [], [], closed ?? [], [], []);

    [Fact]
    public void Combine_DropsAHeldDeletionTheLaterApplyClosed()
    {
        var first = Apply(held: [new HeldEntry("a", "remote", "guard"), new HeldEntry("b", "remote", "guard")]);
        var second = Apply(closed: ["a"]);

        var combined = GitSyncCycle.Combine(first, second);

        Assert.Equal("b", Assert.Single(combined.Held).Id);
    }

    [Fact]
    public void TheReport_CarriesThePushedRemovalAndTheSkippedPush()
    {
        var pushed = new PushOutcome.Pushed(PushSummary.Empty);
        var summary = SyncNowService.Summary(new CycleSummary(
            2, ScanSummary.Empty, null, null, pushed, "incomplete", false, null, RemovalPushed: true));

        Assert.True(summary.RemovalPushed);
        Assert.True(summary.PushSkipped);
        Assert.True(summary.Push.IsPushedCommit);
    }
}
