// session_end syncs the session's changes after the hot tier compaction (#184).

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

public sealed class SessionEndGitSyncTests
{
    private static async Task<JsonElement> End(SessionEndHandler handler)
    {
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.Clone();
    }

    private static SessionEndHandler Handler(Func<IGitSessionSync?>? session, CurrentHost? host = null) =>
        new(new FakeSessionLifecycle(), gitSession: session, currentHost: host);

    [Fact]
    public async Task TheSync_RunsAfterTheCompaction()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("to be compacted"));
        var fake = new FakeGitSessionSync();
        var warmAtSync = -1;
        fake.OnEnd = () => warmAtSync = store.Count(Tier.Warm, ContentType.Memory);
        // a threshold no score reaches: the compaction moves the entry
        var handler = new SessionEndHandler(
            new FakeSessionLifecycle(), store, warmThreshold: 1000, gitSession: () => fake);

        await End(handler);

        Assert.Equal(1, warmAtSync);
    }

    [Theory]
    [InlineData("kiro", false)]
    [InlineData("claude-code", true)]
    [InlineData(null, true)]
    public async Task OnlyKiro_IsNotWaitedOn(string? envHost, bool waitAllowed)
    {
        var fake = new FakeGitSessionSync();

        await End(Handler(() => fake, new CurrentHost(() => envHost)));

        Assert.Equal(new[] { waitAllowed }, fake.EndWaitAllowed);
    }

    [Fact]
    public async Task TheAnswer_CarriesTheOutcomeAndTheCountsReadAfterIt()
    {
        var fake = new FakeGitSessionSync
        {
            Outcome = new SessionSyncOutcome("done", null, 1.5, 3, null, null),
            Report = FakeGitSessionSync.MakeReport(FakeGitSessionSync.MakeBlock(pins: 2, conflicts: 1, held: 4)),
        };

        var sync = (await End(Handler(() => fake))).GetProperty("sync");

        Assert.Equal("done", sync.GetProperty("state").GetString());
        Assert.Equal(3, sync.GetProperty("applied").GetInt32());
        Assert.Equal(2, sync.GetProperty("pinsAwaitingReview").GetInt32());
        Assert.Equal(1, sync.GetProperty("conflicts").GetInt32());
        Assert.Equal(4, sync.GetProperty("deletionsHeld").GetInt32());
        Assert.Equal(new[] { "end", "counts" }, fake.Events);
    }

    [Fact]
    public async Task WithNoSession_SyncIsNull()
    {
        Assert.Equal(JsonValueKind.Null, (await End(Handler(null))).GetProperty("sync").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await End(Handler(() => null))).GetProperty("sync").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThrowingSync_IsReportedAsFailed_AndTheCallSucceeds(bool fromTheFetch)
    {
        var fake = new FakeGitSessionSync { OnEnd = () => throw new InvalidOperationException("boom") };
        Func<IGitSessionSync?> fetch = fromTheFetch ? () => throw new InvalidOperationException("boom") : () => fake;

        var sync = (await End(Handler(fetch))).GetProperty("sync");

        Assert.Equal("failed", sync.GetProperty("state").GetString());
        Assert.Equal("boom", sync.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AThrowingReport_KeepsTheOutcomeOfTheRun()
    {
        var fake = new FakeGitSessionSync
        {
            Outcome = new SessionSyncOutcome("done", null, 1.5, 3, null, null),
            OnRead = () => throw new InvalidOperationException("locked"),
        };

        var sync = (await End(Handler(() => fake))).GetProperty("sync");

        Assert.Equal("done", sync.GetProperty("state").GetString());
        Assert.Equal(3, sync.GetProperty("applied").GetInt32());
        Assert.Equal(0, sync.GetProperty("conflicts").GetInt32());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("lastSuccess").ValueKind);
    }

    [Fact]
    public async Task ACancelOfTheCall_IsNotAFailedSync()
    {
        using var cts = new CancellationTokenSource();
        var fake = new FakeGitSessionSync
        {
            OnEnd = () =>
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Handler(() => fake).ExecuteAsync(null, cts.Token));
    }
}
