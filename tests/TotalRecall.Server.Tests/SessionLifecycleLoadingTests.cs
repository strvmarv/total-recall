using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

/// <summary>What <c>session_start</c> and <c>status</c> say while the background loader works.</summary>
public sealed class SessionLifecycleLoadingTests
{
    private static readonly Func<TimeSpan, CancellationToken, Task> TimeIsUp = (_, _) => Task.CompletedTask;

    private static SessionLifecycle Lifecycle(IBackgroundLoader loader, IStore? store = null) =>
        new(loader, store ?? new SessionLifecycleTests.FakeStore(), new FakeCompactionLog());

    /// <summary>Its memories step ends when the test says so.</summary>
    private sealed class Stuck : IImporter, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();

        public string Name => "stuck";
        public int Runs { get; private set; }
        public void Release() => _release.Set();
        public void Dispose() => _release.Dispose();
        public bool Detect() => true;
        public ImporterScanResult Scan() => new(0, 0, 0);
        public ImportResult ImportKnowledge() => ImportResult.Empty;

        public ImportResult ImportMemories(string? project = null)
        {
            Runs++;
            _release.Wait();
            return new ImportResult(1, 0, []);
        }
    }

    private sealed class Storing(SessionLifecycleTests.FakeStore store) : IImporter
    {
        public string Name => "storing";
        public bool Detect() => true;
        public ImporterScanResult Scan() => new(0, 0, 0);
        public ImportResult ImportKnowledge() => ImportResult.Empty;

        public ImportResult ImportMemories(string? project = null)
        {
            store.Entries[(Tier.Warm, ContentType.Memory)] = [Memory("imported")];
            return new ImportResult(1, 0, []);
        }
    }

    private static Entry Memory(string id, int accessCount = 0) => new(
        id, id, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<SourceTool>.None,
        FSharpOption<string>.None, ListModule.Empty<string>(), 0, 0, 0, accessCount, 1.0, FSharpOption<string>.None,
        FSharpOption<string>.None, "", EntryType.Preference, "{}", 0);

    [Fact]
    public async Task AStuckImporter_DoesNotHoldTheAnswer()
    {
        using var stuck = new Stuck();
        using var loader = TestLoader.Over(new LoaderWork { Importers = [stuck] }, TimeIsUp);

        var answer = await Lifecycle(loader).EnsureInitializedAsync().Soon();

        Assert.Equal(new LoadingStatusDto("running", "memories", null, null, 0), answer.BackgroundTasks!.Loading);
        Assert.Equal("loading_in_progress", answer.Hints[0].Type);
        Assert.Equal(1, answer.Hints[0].Priority);
        Assert.Equal(
            "Still loading memories from other tools in the background. Searches may miss it until it is done; "
            + "the server is usable meanwhile.",
            answer.Hints[0].Summary);
        Assert.Empty(answer.ImportSummary);
        Assert.Null(answer.ProjectDocs);

        stuck.Release();
        await loader.Completion.Soon();
    }

    [Fact]
    public async Task AMemoryImportedInTime_IsInTheCounts_EvenIfTheUsageScanNeverEnds()
    {
        var store = new SessionLifecycleTests.FakeStore();
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loader = TestLoader.Over(
            new LoaderWork
            {
                Importers = [new Storing(store)],
                ScanUsage = ct => { scanning.SetResult(); return Task.Delay(Timeout.Infinite, ct); },
            },
            (_, _) => scanning.Task);

        var answer = await Lifecycle(loader, store).EnsureInitializedAsync().Soon();

        Assert.Equal(1, answer.TierSummary.Warm);
        Assert.Equal(1, Assert.Single(answer.ImportSummary).MemoriesImported);
        Assert.Equal("usage", answer.BackgroundTasks!.Loading!.Step);

        loader.Dispose();
        await loader.Completion.Soon();
    }

    [Fact]
    public async Task Loading_IsLiveOnACachedAnswer()
    {
        using var stuck = new Stuck();
        using var loader = TestLoader.Over(new LoaderWork { Importers = [stuck] }, TimeIsUp);
        var lifecycle = Lifecycle(loader);
        await lifecycle.EnsureInitializedAsync().Soon();

        Assert.Equal("running", (await lifecycle.EnsureInitializedAsync()).BackgroundTasks!.Loading!.State);

        stuck.Release();
        await loader.Completion.Soon();
        var after = await lifecycle.EnsureInitializedAsync();
        Assert.Null(after.BackgroundTasks);
        Assert.DoesNotContain(after.Hints, h => h.Type == "loading_in_progress");
        Assert.Equal(1, stuck.Runs);
    }

    [Fact]
    public async Task TheHint_IsExemptFromTheCapOfFive()
    {
        var store = new SessionLifecycleTests.FakeStore();
        // A full hot tier, two corrections and two memories used often: five hints.
        store.Entries[(Tier.Hot, ContentType.Memory)] = Enumerable.Range(0, 5).Select(i => Memory("h" + i)).ToList();
        store.Entries[(Tier.Warm, ContentType.Memory)] =
            Enumerable.Range(0, 8).Select(i => Memory("m" + i, accessCount: 4)).ToList();
        var filter = new Dictionary<string, string> { ["entry_type"] = "correction" };
        store.ByMetadata[SessionLifecycleTests.FakeStore.MetaKey(Tier.Warm, ContentType.Memory, filter)] =
            store.Entries[(Tier.Warm, ContentType.Memory)];
        var capped = (await new SessionLifecycle(null, store, new FakeCompactionLog()).EnsureInitializedAsync()).Hints;
        Assert.Equal(5, capped.Count);

        using var stuck = new Stuck();
        using var loader = TestLoader.Over(new LoaderWork { Importers = [stuck] }, TimeIsUp);
        var hints = (await Lifecycle(loader, store).EnsureInitializedAsync().Soon()).Hints;

        Assert.Equal("loading_in_progress", hints[0].Type);
        Assert.Equal(capped.Select(h => h.EntryId), hints.Skip(1).Select(h => h.EntryId));

        stuck.Release();
        await loader.Completion.Soon();
    }

    [Fact]
    public async Task ACancelledCall_DoesNotStartASecondLoader_AndTheNextAnswers()
    {
        using var stuck = new Stuck();
        var opened = 0;
        using var loader = new BackgroundLoader(
            _ => { opened++; return new LoaderWork { Importers = [stuck] }; },
            new BackgroundLoaderOptions((_, ct) => Task.Delay(Timeout.Infinite, ct)));
        var lifecycle = Lifecycle(loader);
        using var cts = new CancellationTokenSource();
        var cancelled = lifecycle.EnsureInitializedAsync(cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Soon());
        Assert.False(lifecycle.IsInitialized);
        Assert.Equal(LoadState.Running, loader.Snapshot().State);

        var next = lifecycle.EnsureInitializedAsync();
        stuck.Release();
        Assert.Equal("stuck", Assert.Single((await next.Soon()).ImportSummary).Tool);
        await loader.Completion.Soon();
        Assert.Equal(1, opened);
        Assert.Equal(1, stuck.Runs);
    }

    [Fact]
    public async Task SessionRefreshFirst_StartsTheLoader()
    {
        var importer = new FakeImporter("a", detect: true);
        using var loader = TestLoader.Over(importer);

        await new SessionRefreshHandler(Lifecycle(loader)).ExecuteAsync(null, CancellationToken.None).Soon();

        await loader.Completion.Soon();
        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Equal(1, importer.ImportMemoriesCalls);
    }

    // ---- status and session_start over one snapshot ----

    private static async Task<JsonElement> Status(LoadSnapshot now)
    {
        var handler = new StatusHandler(
            new FakeStore(), new FakeSessionLifecycle(), new StatusOptions("/nonexistent/x.db", "m", 384), loading: () => now);
        return Json(await handler.ExecuteAsync(null, CancellationToken.None)).GetProperty("backgroundTasks");
    }

    private static JsonElement Json(ToolCallResult result) => JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();

    private sealed class Says(LoadSnapshot now) : IBackgroundLoader
    {
        public bool? Deferred { get; private set; }
        public void Start(bool deferSelfTest = false) => Deferred = deferSelfTest;
        public Task WaitForFirstStepsAsync(CancellationToken ct) => Task.CompletedTask;
        public LoadSnapshot Snapshot() => now;
        public IReadOnlyList<ImportedByHost> Imported() => [];
    }

    [Fact]
    public async Task Status_ShowsCompletedAndFailed_SessionStartOnlyFailed()
    {
        var completed = new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0);
        var failed = new LoadSnapshot(LoadState.Failed, LoadStep.SelfTest, null, null, 2);

        Assert.Equal("completed", (await Status(completed)).GetProperty("loading").GetProperty("state").GetString());
        var shown = (await Status(failed)).GetProperty("loading");
        Assert.Equal("failed", shown.GetProperty("state").GetString());
        Assert.Equal("selfTest", shown.GetProperty("step").GetString());
        Assert.Equal(2, shown.GetProperty("errors").GetInt32());

        Assert.Null((await Lifecycle(new Says(completed)).EnsureInitializedAsync()).BackgroundTasks);
        var answer = await Lifecycle(new Says(failed)).EnsureInitializedAsync();
        Assert.Equal(new LoadingStatusDto("failed", "selfTest", null, null, 2), answer.BackgroundTasks!.Loading);
        Assert.DoesNotContain(answer.Hints, h => h.Type == "loading_in_progress"); // it is over
    }

    [Theory]
    [InlineData(LoadState.NotStarted)]
    [InlineData(LoadState.Cancelled)]
    public async Task NothingIsSaid_BeforeTheStartAndAfterACancel(LoadState state)
    {
        var now = new LoadSnapshot(state, LoadStep.Memories, null, null, 0);

        Assert.Equal(JsonValueKind.Null, (await Status(now)).ValueKind);
        Assert.Null(LoadingReport.ForSessionStart(now));
        Assert.Null(LoadingReport.HintFor(now));
    }

    [Theory]
    [InlineData(LoadStep.Memories, "memories", "memories from other tools")]
    [InlineData(LoadStep.Usage, "usage", "token usage")]
    [InlineData(LoadStep.Knowledge, "knowledge", "project docs and other knowledge")]
    [InlineData(LoadStep.SelfTest, "selfTest", "the self-test")]
    public void EachStep_HasItsNameAndItsWords(LoadStep step, string name, string words)
    {
        var now = new LoadSnapshot(LoadState.Running, step, null, null, 1);

        Assert.Equal(new LoadingStatusDto("running", name, null, null, 1), LoadingReport.ForStatus(now));
        Assert.StartsWith("Still loading " + words + " in the background. ", LoadingReport.HintFor(now)!.Summary);
    }

    [Fact]
    public async Task Files_AreCounted_InTheFieldAndTheHint()
    {
        var now = new LoadSnapshot(LoadState.Running, LoadStep.Knowledge, 3, 172, 0);

        var loading = (await Status(now)).GetProperty("loading");
        Assert.Equal(3, loading.GetProperty("done").GetInt32());
        Assert.Equal(172, loading.GetProperty("total").GetInt32());
        Assert.Equal(
            "Still loading project docs and other knowledge in the background (3/172 files). Searches may miss it "
            + "until it is done; the server is usable meanwhile.",
            LoadingReport.HintFor(now)!.Summary);
    }

    [Fact]
    public async Task Waiting_IsReported_WithNullCounts()
    {
        var now = new LoadSnapshot(LoadState.Waiting, LoadStep.Knowledge, null, null, 0);

        var answer = await Lifecycle(new Says(now)).EnsureInitializedAsync();

        Assert.Equal(new LoadingStatusDto("waiting", "knowledge", null, null, 0), answer.BackgroundTasks!.Loading);
        Assert.Equal(
            "Project docs and other knowledge are waiting: another total-recall process is using the database. "
            + "Searches may miss them until they are loaded; the server is usable meanwhile.",
            answer.Hints[0].Summary);
        Assert.Equal(JsonValueKind.Null, (await Status(now)).GetProperty("loading").GetProperty("done").ValueKind);
    }

    // ---- the self-test ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeferredSelfTest_IsPassedToTheLoader(bool defer)
    {
        var loader = new Says(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0));

        await Lifecycle(loader).EnsureInitializedAsync(deferSmokeTest: defer, CancellationToken.None);

        Assert.Equal(defer, loader.Deferred);
    }

    [Fact]
    public async Task AFailedSelfTest_IsReportedOnce_OnACachedAnswerToo()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var failures = new SmokeTestFailureStore(new SqliteStore(conn), "4.6.0");
        using var loader = TestLoader.Over();
        var handler = new SessionStartHandler(Lifecycle(loader), takeSmokeTestFailure: failures.Take);
        async Task<JsonElement> SmokeTest() =>
            Json(await handler.ExecuteAsync(null, CancellationToken.None).Soon()).GetProperty("smokeTest");

        Assert.Equal(JsonValueKind.Null, (await SmokeTest()).ValueKind);
        failures.Keep(new SmokeTestResult(false, "exact match rate 72.7% is below the 80% threshold"));

        var reported = await SmokeTest();
        Assert.False(reported.GetProperty("passed").GetBoolean());
        Assert.Contains("below the 80% threshold", reported.GetProperty("notes").GetString());
        Assert.Equal(JsonValueKind.Null, (await SmokeTest()).ValueKind);
    }

    [Fact]
    public async Task AFailureThatCannotBeRead_DoesNotFailSessionStart()
    {
        var handler = new SessionStartHandler(
            new FakeSessionLifecycle(), takeSmokeTestFailure: () => throw new InvalidOperationException("locked"));

        var result = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(JsonValueKind.Null, Json(result).GetProperty("smokeTest").ValueKind);
    }
}
