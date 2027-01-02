// session_start pulls through the git session sync and reports `sync`, `syncArrivals` and the sync hints (#184).

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

public sealed class SessionStartGitSyncTests
{
    private sealed class Lifecycle(List<string> events) : ISessionLifecycle
    {
        public Exception? Throw { get; set; }
        public bool? Deferred { get; private set; }
        public string SessionId => "s";
        public bool IsInitialized => false;

        public Task<SessionInitResult> EnsureInitializedAsync(CancellationToken ct = default) =>
            EnsureInitializedAsync(false, ct);

        public Task<SessionInitResult> EnsureInitializedAsync(bool deferSmokeTest, CancellationToken ct)
        {
            events.Add("init");
            Deferred = deferSmokeTest;
            if (Throw is not null) throw Throw;
            return Task.FromResult(FakeSessionLifecycle.MakeDefaultResult("s") with
            {
                Hints = new List<Hint> { new() { Type = "content", Summary = "c" } },
            });
        }

        public Task<RefreshResult> RefreshAsync(string? task = null, CancellationToken ct = default) =>
            Task.FromResult(new RefreshResult());
    }

    private static async Task<JsonElement> Call(FakeGitSessionSync? fake, Lifecycle? lifecycle = null)
    {
        var handler = new SessionStartHandler(
            lifecycle ?? new Lifecycle(fake?.Events ?? new()), gitSession: () => fake);
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();
    }

    private static string[] HintTypes(JsonElement root) =>
        root.GetProperty("hints").EnumerateArray().Select(h => h.GetProperty("type").GetString()!).ToArray();

    private static ReviewItem Item(string kind, string id, string? current = null, params ConflictLoser[] losers) => new(
        kind, id, "open", null, null, "hash-" + id, 1_700_000_000_000L, "laptop", "o/r", null, "incoming", true,
        "local entry", current, false, losers);

    [Fact]
    public async Task ThePullStartsBeforeTheInit_AndIsDisposedAfterTheResponse()
    {
        var fake = new FakeGitSessionSync();
        fake.Report = FakeGitSessionSync.MakeReport(FakeGitSessionSync.MakeBlock(), raw: "v1");

        await Call(fake);

        Assert.Equal(new[] { "start", "init", "read", "clear", "dispose" }, fake.Events);
    }

    [Fact]
    public async Task TheProgressSink_IsPassedToThePull()
    {
        var fake = new FakeGitSessionSync();
        var handler = new SessionStartHandler(new Lifecycle(fake.Events), gitSession: () => fake);
        Action<string> sink = _ => { };

        await handler.ExecuteAsync(null, sink, CancellationToken.None);

        Assert.Same(sink, fake.Progress);

        await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.Null(fake.Progress);
    }

    [Fact]
    public async Task ThePullIsDisposed_WhenTheInitThrows()
    {
        var fake = new FakeGitSessionSync();
        var lifecycle = new Lifecycle(fake.Events) { Throw = new InvalidOperationException("boom") };
        var handler = new SessionStartHandler(lifecycle, gitSession: () => fake);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(null, CancellationToken.None));

        Assert.Equal(new[] { "start", "init", "dispose" }, fake.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitPastTheSoftLimit_DefersTheSmokeTest(bool pastSoft)
    {
        var fake = new FakeGitSessionSync { WaitedPastSoft = pastSoft };
        var lifecycle = new Lifecycle(fake.Events);

        await Call(fake, lifecycle);

        Assert.Equal(pastSoft, lifecycle.Deferred);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("continuing")]
    [InlineData("skipped")]
    [InlineData("busy")]
    [InlineData("not-joined")]
    [InlineData("needs-auth")]
    [InlineData("format-too-new")]
    [InlineData("public-repo")]
    [InlineData("no-git")]
    [InlineData("failed")]
    [InlineData("refused")]
    [InlineData("off")]
    public async Task EachState_IsReportedAndTheCallSucceeds(string state)
    {
        var last = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var fake = new FakeGitSessionSync
        {
            Outcome = new SessionSyncOutcome(state, "why", 1.5, 3, 7L, "old error", 24L),
        };
        fake.Report = FakeGitSessionSync.MakeReport(
            FakeGitSessionSync.MakeBlock(lastSuccess: last, pins: 1, conflicts: 2, held: 3));

        var sync = (await Call(fake)).GetProperty("sync");

        Assert.Equal(state, sync.GetProperty("state").GetString());
        Assert.Equal("why", sync.GetProperty("reason").GetString());
        Assert.Equal(1.5, sync.GetProperty("seconds").GetDouble());
        Assert.Equal(3, sync.GetProperty("applied").GetInt32());
        Assert.Equal(7, sync.GetProperty("remaining").GetInt64());
        Assert.Equal(24, sync.GetProperty("etaSeconds").GetInt64());
        Assert.Equal(1, sync.GetProperty("pinsAwaitingReview").GetInt32());
        Assert.Equal(2, sync.GetProperty("conflicts").GetInt32());
        Assert.Equal(3, sync.GetProperty("deletionsHeld").GetInt32());
        Assert.Equal(SyncCycle.okValue(last), sync.GetProperty("lastSuccess").GetString());
        Assert.Equal("old error", sync.GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task WithoutASession_BothFieldsAreNull()
    {
        var root = await Call(null);

        Assert.Equal(JsonValueKind.Null, root.GetProperty("sync").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("syncArrivals").ValueKind);
        Assert.Equal(new[] { "content" }, HintTypes(root));
    }

    [Fact]
    public async Task NullFieldsOfSync_AreWrittenAsNull()
    {
        var fake = new FakeGitSessionSync { Outcome = new("done", null, 0, null, null, null) };

        var root = await Call(fake);

        var sync = root.GetProperty("sync");
        foreach (var name in new[] { "reason", "applied", "remaining", "etaSeconds", "lastError" })
            Assert.Equal(JsonValueKind.Null, sync.GetProperty(name).ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("syncArrivals").ValueKind);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("read")]
    public async Task AThrowingSync_GivesFailed_AndTheCallSucceeds(string where)
    {
        var fake = new FakeGitSessionSync();
        Action boom = () => throw new InvalidOperationException("kaput");
        if (where == "start") fake.OnStart = boom;
        else fake.OnRead = boom;

        var root = await Call(fake);

        Assert.Equal("failed", root.GetProperty("sync").GetProperty("state").GetString());
        Assert.Equal("kaput", root.GetProperty("sync").GetProperty("reason").GetString());
        Assert.Contains("init", fake.Events);
        Assert.Empty(fake.Cleared);
    }

    [Fact]
    public async Task AThrowingRead_KeepsTheHintOfAStoredError()
    {
        var fake = new FakeGitSessionSync
        {
            Outcome = new("done", null, 0, null, null, "push failed"),
            OnRead = () => throw new InvalidOperationException("kaput"),
        };

        var root = await Call(fake);

        Assert.Equal(new[] { "sync_stale", "content" }, HintTypes(root));
        Assert.Contains("last error: \"push failed\"", Single(root, "sync_stale").Summary);
        Assert.Empty(fake.Cleared);
    }

    [Fact]
    public async Task AThrowingRead_DropsTheEtaOfAHandOver()
    {
        var fake = new FakeGitSessionSync
        {
            Outcome = new("continuing", "many changes", 10, null, 7L, null, 24L),
            OnRead = () => throw new InvalidOperationException("kaput"),
        };

        var sync = (await Call(fake)).GetProperty("sync");

        Assert.Equal("failed", sync.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("etaSeconds").ValueKind);
    }

    [Fact]
    public async Task ArrivalsWithoutARawValue_ArePresented_AndNotCleared()
    {
        var fake = new FakeGitSessionSync();
        fake.Report = FakeGitSessionSync.MakeReport(
            FakeGitSessionSync.MakeBlock(), arrivals: SyncArrivals.removed(SyncArrivals.empty), raw: null);

        var block = (await Call(fake)).GetProperty("syncArrivals");

        Assert.Equal(1, block.GetProperty("counts").GetProperty("removed").GetInt32());
        Assert.Empty(fake.Cleared);
    }

    [Fact]
    public async Task ASessionThatCannotBeFetched_GivesFailed()
    {
        var handler = new SessionStartHandler(
            new Lifecycle(new()), gitSession: () => throw new InvalidOperationException("gone"));

        var result = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        var sync = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("sync");
        Assert.Equal("failed", sync.GetProperty("state").GetString());
        Assert.Equal("gone", sync.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("dispose")]
    public async Task AThrowAfterTheResponse_DoesNotFailTheCall(string where)
    {
        var fake = new FakeGitSessionSync();
        fake.Report = FakeGitSessionSync.MakeReport(FakeGitSessionSync.MakeBlock(), raw: "v1");
        Action boom = () => throw new InvalidOperationException("kaput");
        if (where == "clear") fake.OnClear = boom;
        else fake.OnDispose = boom;

        var root = await Call(fake);

        Assert.Equal("done", root.GetProperty("sync").GetProperty("state").GetString());
        Assert.Equal("dispose", fake.Events[^1]);
    }

    [Fact]
    public async Task ACancelledCall_StaysCancelled()
    {
        using var cts = new CancellationTokenSource();
        var fake = new FakeGitSessionSync
        {
            OnStart = () => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
        };
        var handler = new SessionStartHandler(new Lifecycle(fake.Events), gitSession: () => fake);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.ExecuteAsync(null, cts.Token));
    }

    [Fact]
    public async Task Arrivals_ArePresented_AndClearedByTheValueRead()
    {
        var arrivals = SyncArrivals.merge(
            SyncArrivals.inserted(
                Tier.Cold, "desktop", new SyncArrivals.Preview("m1", "cold", "o/r", "text one"), SyncArrivals.empty),
            SyncArrivals.removed(SyncArrivals.updated("laptop", SyncArrivals.empty)));
        var fake = new FakeGitSessionSync();
        fake.Report = FakeGitSessionSync.MakeReport(
            FakeGitSessionSync.MakeBlock(),
            new[]
            {
                Item("pin-edit", "p1", current: "pinned here"),
                Item("conflict", "c1", null, new ConflictLoser("remote", "desktop", "s", "loser", false)),
            },
            arrivals, raw: "raw-value");

        var block = (await Call(fake)).GetProperty("syncArrivals");

        Assert.Equal(new[] { "desktop", "laptop" }, block.GetProperty("fromMachines").EnumerateArray().Select(e => e.GetString()));
        var counts = block.GetProperty("counts");
        Assert.Equal(0, counts.GetProperty("hot").GetInt32());
        Assert.Equal(0, counts.GetProperty("warm").GetInt32());
        Assert.Equal(1, counts.GetProperty("cold").GetInt32());
        Assert.Equal(1, counts.GetProperty("updated").GetInt32());
        Assert.Equal(1, counts.GetProperty("removed").GetInt32());

        var pin = block.GetProperty("waiting")[0];
        Assert.Equal("pin-edit", pin.GetProperty("kind").GetString());
        Assert.Equal("p1", pin.GetProperty("id").GetString());
        Assert.Equal("hash-p1", pin.GetProperty("record_hash").GetString());
        Assert.Equal("o/r", pin.GetProperty("project").GetString());
        Assert.Equal("laptop", pin.GetProperty("machine").GetString());
        Assert.Equal(1_700_000_000_000L, pin.GetProperty("when").GetInt64());
        Assert.Equal("incoming", pin.GetProperty("text").GetString());
        Assert.True(pin.GetProperty("textCut").GetBoolean());
        Assert.Equal("pinned here", pin.GetProperty("currentText").GetString());
        Assert.False(pin.GetProperty("currentTextCut").GetBoolean());
        Assert.Equal(0, pin.GetProperty("alternatives").GetArrayLength());

        var loser = block.GetProperty("waiting")[1].GetProperty("alternatives")[0];
        Assert.Equal("remote", loser.GetProperty("side").GetString());
        Assert.Equal("desktop", loser.GetProperty("machine").GetString());
        Assert.Equal("loser", loser.GetProperty("text").GetString());
        Assert.False(loser.GetProperty("textCut").GetBoolean());

        Assert.Equal(0, block.GetProperty("waitingOmitted").GetInt32());
        var preview = block.GetProperty("previews")[0];
        Assert.Equal("m1", preview.GetProperty("id").GetString());
        Assert.Equal("cold", preview.GetProperty("tier").GetString());
        Assert.Equal("o/r", preview.GetProperty("project").GetString());
        Assert.Equal("text one", preview.GetProperty("text").GetString());
        Assert.Equal(0, block.GetProperty("previewsOmitted").GetInt32());
        Assert.Equal(new string?[] { "raw-value" }, fake.Cleared);
    }

    [Fact]
    public async Task MoreThanFiftyWaiting_AreCutAndCounted()
    {
        var fake = new FakeGitSessionSync();
        fake.Report = FakeGitSessionSync.MakeReport(
            FakeGitSessionSync.MakeBlock(), Enumerable.Range(0, 51).Select(i => Item("new-pin", "n" + i)).ToArray());

        var block = (await Call(fake)).GetProperty("syncArrivals");

        Assert.Equal(50, block.GetProperty("waiting").GetArrayLength());
        Assert.Equal(1, block.GetProperty("waitingOmitted").GetInt32());
    }

    private static async Task<JsonElement> WithHints(
        SyncReport.Block block, string state = "done", string? priorError = null)
    {
        var fake = new FakeGitSessionSync { Outcome = new(state, null, 0, null, null, priorError) };
        fake.Report = FakeGitSessionSync.MakeReport(block);
        return await Call(fake);
    }

    private static Hint Single(JsonElement root, string type)
    {
        var hint = root.GetProperty("hints").EnumerateArray().Single(h => h.GetProperty("type").GetString() == type);
        return new Hint { Type = type, Summary = hint.GetProperty("summary").GetString()! };
    }

    [Fact]
    public async Task NothingToSay_AddsNoHint() =>
        Assert.Equal(new[] { "content" }, HintTypes(await WithHints(FakeGitSessionSync.MakeBlock())));

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public async Task WaitingItems_RaiseSyncWaiting(int pins, int conflicts, int held)
    {
        var root = await WithHints(FakeGitSessionSync.MakeBlock(pins: pins, conflicts: conflicts, held: held));

        Assert.Equal(new[] { "sync_waiting", "content" }, HintTypes(root));
        Assert.Contains("total-recall sync review list", Single(root, "sync_waiting").Summary);
    }

    [Fact]
    public async Task BlockedMemories_RaiseSyncBlocked()
    {
        var root = await WithHints(FakeGitSessionSync.MakeBlock(blocked: 4));

        Assert.Contains("4", Single(root, "sync_blocked").Summary);
        Assert.Contains("total-recall sync status", Single(root, "sync_blocked").Summary);
    }

    [Fact]
    public async Task NotJoined_RaisesSyncNotJoined()
    {
        var root = await WithHints(FakeGitSessionSync.MakeBlock(), state: "not-joined");

        Assert.Contains("total-recall sync join <address>", Single(root, "sync_not_joined").Summary);
    }

    [Fact]
    public async Task AnErrorStoredBeforeThePull_RaisesSyncStale_EvenAfterASuccess()
    {
        var root = await WithHints(FakeGitSessionSync.MakeBlock(), priorError: "push failed");

        Assert.Contains("push failed", Single(root, "sync_stale").Summary);
        Assert.EndsWith(". Run: total-recall sync status", Single(root, "sync_stale").Summary);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("off")]
    public async Task AnOldLastSuccess_RaisesSyncStale(string state)
    {
        var root = await WithHints(
            FakeGitSessionSync.MakeBlock(lastSuccess: DateTimeOffset.UtcNow.AddHours(-2)), state);

        Assert.Contains("2 hours ago", Single(root, "sync_stale").Summary);
        Assert.EndsWith(". Run: total-recall sync status", Single(root, "sync_stale").Summary);
    }

    [Fact]
    public void NoLastSuccess_RaisesSyncStale()
    {
        var block = SyncReport.unreadable("r", "main", "x");
        var never = new SyncReport.Block(
            block.Remote, block.Branch, null, null, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, block.ClockWarnings, 0, null, null);

        var hints = SyncHints.Build(new("done", null, 0, null, null, null), never, DateTimeOffset.UtcNow);

        Assert.Equal("sync_stale", Assert.Single(hints).Type);
    }

    [Fact]
    public async Task APullThatSucceededAfterALongGap_RaisesNoSyncStale() =>
        // the block is read after the wait, so it carries the pull's success
        Assert.Equal(new[] { "content" }, HintTypes(await WithHints(
            FakeGitSessionSync.MakeBlock(lastSuccess: DateTimeOffset.UtcNow))));

    [Fact]
    public async Task AContinuingStartWithNoError_RaisesNoSyncStale() =>
        Assert.Equal(new[] { "content" }, HintTypes(await WithHints(
            FakeGitSessionSync.MakeBlock(lastSuccess: DateTimeOffset.UtcNow.AddDays(-2)), state: "continuing")));

    [Fact]
    public async Task NoRemote_RaisesNoSyncStale() =>
        Assert.Equal(new[] { "content" }, HintTypes(await WithHints(
            FakeGitSessionSync.MakeBlock(lastSuccess: DateTimeOffset.UtcNow.AddDays(-2), remote: false),
            priorError: "x")));

    private sealed class NoCompactionLog : ICompactionLogReader
    {
        public long? GetLastActivityTimestampBefore(long beforeMs) => null;
        public IReadOnlyList<CompactionAnalyticsRow> GetAllForAnalytics(long? sinceTimestamp = null)
            => Array.Empty<CompactionAnalyticsRow>();
        public IReadOnlyList<CompactionMovementRow> GetRecentMovements(int limit)
            => Array.Empty<CompactionMovementRow>();
        public CompactionMovementRow? GetByTargetEntryId(string targetEntryId) => null;
    }

    [Fact]
    public async Task ADeferredSelfTest_StillReportsAFailureOfAnEarlierRun()
    {
        var fake = new FakeGitSessionSync { WaitedPastSoft = true };
        var handler = new SessionStartHandler(
            new Lifecycle(fake.Events), gitSession: () => fake,
            takeSmokeTestFailure: () => new SmokeTestResult(false, "too few matches"));

        var result = await handler.ExecuteAsync(null, CancellationToken.None);

        var smokeTest = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("smokeTest");
        Assert.Equal("too few matches", smokeTest.GetProperty("notes").GetString());
    }

    /// <summary>
    /// The real registry, lifecycle and loader; only the pull and the importer are fakes, because a pull of the real
    /// composition cannot be held without a joined repository.
    /// </summary>
    [Fact]
    public async Task AHeldPull_IsWaitedFor_BeforeTheLoaderStartsAnyImporter()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        var pull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeGitSessionSync
        {
            Pull = pull.Task,
            Report = FakeGitSessionSync.MakeReport(FakeGitSessionSync.MakeBlock(pins: 1)),
        };
        using var importing = new ManualResetEventSlim();
        var opened = 0;
        using var loader = new BackgroundLoader(
            _ => { opened++; return new LoaderWork { Importers = [new Waiting(importing)] }; },
            new BackgroundLoaderOptions((_, _) => Task.CompletedTask, TextWriter.Null));
        var registry = ServerComposition.BuildRegistry(
            store, new FakeVectorSearch(), new RecordingFakeEmbedder(), new RecordingFakeHybridSearch(),
            new RecordingFakeFileIngester(), new FakeCompactionLog(),
            new SessionLifecycle(loader, store, new NoCompactionLog()), new StatusOptions("/nonexistent/x.db", "m", 384),
            loader: loader, gitSession: () => fake);
        Assert.True(registry.TryGet("session_start", out var handler));

        var call = handler!.ExecuteAsync(null, CancellationToken.None);

        Assert.Equal(new[] { "start" }, fake.Events);
        Assert.Equal(LoadState.NotStarted, loader.Snapshot().State);
        Assert.Equal(0, opened);

        pull.SetResult();
        var root = JsonDocument.Parse((await call.Soon()).Content[0].Text).RootElement;
        Assert.Equal("running", root.GetProperty("backgroundTasks").GetProperty("loading").GetProperty("state").GetString());
        // what waits for the person first, then what is still loading
        Assert.Equal(new[] { "sync_waiting", "loading_in_progress" }, HintTypes(root).Take(2));

        importing.Set();
        await loader.Completion.Soon();
        Assert.Equal(1, opened);
    }

    private sealed class Waiting(ManualResetEventSlim release) : IImporter
    {
        public string Name => "waiting";
        public bool Detect() => true;
        public ImporterScanResult Scan() => new(0, 0, 0);
        public ImportResult ImportKnowledge() => ImportResult.Empty;

        public ImportResult ImportMemories(string? project = null)
        {
            release.Wait();
            return ImportResult.Empty;
        }
    }

    [Fact]
    public async Task AHostFileThePullBrought_IsNotImportedAgain()
    {
        var home = Path.Combine(Path.GetTempPath(), "tr-pull-import-" + Guid.NewGuid().ToString("N"));
        var memory = Path.Combine(home, "projects", "p", "memory");
        Directory.CreateDirectory(memory);
        File.WriteAllText(Path.Combine(memory, "fact.md"), "the other machine learned this\n");
        try
        {
            using var first = SqliteConnection.Open(":memory:");
            var other = Importer(first);
            Assert.Equal(1, other.ImportMemories().Imported);
            string hash;
            using (var cmd = first.CreateCommand())
            {
                cmd.CommandText = "SELECT content_hash FROM import_log";
                hash = (string)cmd.ExecuteScalar()!;
            }

            // the loader works beside the lifecycle, so over a connection of its own, as in a server
            var db = Path.Combine(home, "total-recall.db");
            using var conn = SqliteConnection.Open(db, pooling: false);
            MigrationRunner.RunMigrations(conn);
            using var loaderConn = SqliteConnection.Open(db, pooling: false);
            using var loader = TestLoader.Over(Importer(loaderConn));
            var fake = new FakeGitSessionSync
            {
                // what a pull writes for the record it inserts
                OnStart = () => new ImportLog(conn).LogImport(
                    "git-sync", "sync:m1", hash, "m1", Tier.Warm, ContentType.Memory),
            };
            var lifecycle = new SessionLifecycle(
                loader, new SqliteStore(conn), new NoCompactionLog());
            var handler = new SessionStartHandler(lifecycle, gitSession: () => fake);

            var result = await handler.ExecuteAsync(null, CancellationToken.None).Soon();
            await loader.Completion.Soon();

            var summary = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("importSummary")[0];
            Assert.Equal(0, summary.GetProperty("memoriesImported").GetInt32());
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }

        ClaudeCodeImporter Importer(Microsoft.Data.Sqlite.SqliteConnection conn)
        {
            MigrationRunner.RunMigrations(conn);
            return new ClaudeCodeImporter(
                new SqliteStore(conn), new RecordingFakeEmbedder(), new FakeVectorSearch(), new ImportLog(conn), home);
        }
    }
}
