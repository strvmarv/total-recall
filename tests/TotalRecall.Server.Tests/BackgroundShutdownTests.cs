// tests/TotalRecall.Server.Tests/BackgroundShutdownTests.cs
//
// #226: returning from Main runs ONNX Runtime's native static destructors. A background worker still inside ONNX
// Runtime at that moment dies with SIGSEGV. ServerCompositionHandles.Dispose therefore cancels the background work
// and waits for it for a bounded time, and ShutdownExit ends the process without the destructors when the wait ran
// out. Every wait here is on a gate or an injected delay, never on elapsed time.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

public sealed class BackgroundShutdownTests
{
    [Fact]
    public async Task Dispose_WaitsForTheReindexWorkerToLeaveTheEmbedder()
    {
        using var worker = await BlockedReindex.StartAsync();
        var workerDoneWhenResourceClosed = false;
        var handles = Handles(
            new Resource(() => workerDoneWhenResourceClosed = worker.Task.IsCompleted),
            reindexCts: worker.Cts, reindexTask: worker.Task);
        var waiting = NeverEndingDelay(handles);

        var dispose = Task.Run(handles.Dispose);

        Assert.Same(waiting, await Task.WhenAny(waiting, dispose));
        Assert.Equal(ServerCompositionHandles.BackgroundStopWait, await waiting);
        Assert.False(dispose.IsCompleted);

        worker.Embedder.Release();
        await dispose;

        Assert.True(worker.Task.IsCompleted);
        Assert.True(worker.Embedder.Disposed);
        Assert.True(workerDoneWhenResourceClosed);
        Assert.False(handles.BackgroundWorkStillRunning);
        Assert.Equal(1, worker.Embedder.Calls); // cancelled: no further embed
    }

    [Fact]
    public async Task Dispose_WhenTheWaitRunsOut_ReportsItAndTheProcessIsEndedWithoutDestructors()
    {
        using var worker = await BlockedReindex.StartAsync();
        var handles = Handles(new Resource(), reindexCts: worker.Cts, reindexTask: worker.Task);
        handles.ShutdownDelay = (_, _) => Task.CompletedTask;

        handles.Dispose();
        var exits = new List<int>();
        ShutdownExit.IfBackgroundWorkStillRunning(handles, 3, exits.Add);

        Assert.True(handles.BackgroundWorkStillRunning);
        Assert.Equal(new[] { 3 }, exits);
        worker.Embedder.Release();
        await worker.Task;
    }

    [Fact]
    public void Dispose_WithNoBackgroundWork_DoesNotWait()
    {
        var handles = Handles(new Resource(), reindexTask: Task.CompletedTask);
        var delays = 0;
        handles.ShutdownDelay = (_, _) => { delays++; return Task.CompletedTask; };

        handles.Dispose();
        var exits = new List<int>();
        ShutdownExit.IfBackgroundWorkStillRunning(handles, 0, exits.Add);

        Assert.Equal(0, delays);
        Assert.False(handles.BackgroundWorkStillRunning);
        Assert.Empty(exits);
    }

    [Fact]
    public async Task Dispose_WaitsForARunningArchivePass()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var pass = new ArchivePass(() => { entered.SetResult(); release.Wait(); return null; }, () => true);
        pass.Kick();
        await entered.Task;
        var handles = Handles(new Resource(), archivePass: pass);
        var waiting = NeverEndingDelay(handles);

        var dispose = Task.Run(handles.Dispose);

        Assert.Same(waiting, await Task.WhenAny(waiting, dispose));
        Assert.False(dispose.IsCompleted);
        release.Set();
        await dispose;
        Assert.False(handles.BackgroundWorkStillRunning);
    }

    [Fact]
    public async Task Dispose_WaitsForARunningGitSync()
    {
        var sync = new LiveSync();
        var handles = Handles(new Resource(), gitSync: sync);
        var waiting = NeverEndingDelay(handles);

        var dispose = Task.Run(handles.Dispose);

        Assert.Same(waiting, await Task.WhenAny(waiting, dispose));
        Assert.False(dispose.IsCompleted);
        sync.Finish();
        await dispose;
        Assert.False(handles.BackgroundWorkStillRunning);
    }

    [Fact]
    public async Task Dispose_WaitsForTheLoader()
    {
        var embedder = new GatedEmbedder();
        BackgroundLoader loader = new(ct =>
        {
            var cancellable = new CancellableEmbedder(embedder, ct);
            return new LoaderWork
            {
                Importers = [new EmbeddingImporter(cancellable)],
                OnDispose = cancellable.Dispose,
            };
        });
        loader.Start();
        await embedder.Entered;
        var handles = Handles(new Resource(), loader: loader);
        var waiting = NeverEndingDelay(handles);

        var dispose = Task.Run(handles.Dispose);

        Assert.Same(waiting, await Task.WhenAny(waiting, dispose));
        Assert.Equal(ServerCompositionHandles.BackgroundStopWait, await waiting);
        Assert.False(dispose.IsCompleted);

        embedder.Release();
        await dispose;

        Assert.False(handles.BackgroundWorkStillRunning);
        Assert.True(embedder.Disposed);
        Assert.Equal(1, embedder.Calls); // cancelled: no further embed
        Assert.Equal(LoadState.Cancelled, loader.Snapshot().State);
    }

    [Fact]
    public async Task Dispose_WhenTheLoaderDoesNotStopInTime_ReportsIt()
    {
        var embedder = new GatedEmbedder();
        BackgroundLoader loader = new(_ => new LoaderWork { Importers = [new EmbeddingImporter(embedder)] });
        loader.Start();
        await embedder.Entered;
        var handles = Handles(new Resource(), loader: loader);
        handles.ShutdownDelay = (_, _) => Task.CompletedTask;

        handles.Dispose();

        Assert.True(handles.BackgroundWorkStillRunning);
        embedder.Release();
        await loader.Completion;
    }

    [Fact]
    public async Task Dispose_CancelsTheGitSync_AndDisposesItOnlyOnceItEnded()
    {
        var sync = new LiveSync();
        var handles = Handles(new Resource(), gitSync: sync);
        var waiting = NeverEndingDelay(handles);

        var dispose = Task.Run(handles.Dispose);

        Assert.Same(waiting, await Task.WhenAny(waiting, dispose));
        Assert.True(sync.Cancelled);
        Assert.False(sync.Disposed);
        sync.Finish();
        await dispose;
        Assert.True(sync.Disposed);
    }

    // ---- helpers ---------------------------------------------------------------

    private static ServerCompositionHandles Handles(
        IDisposable resource, CancellationTokenSource? reindexCts = null, Task? reindexTask = null,
        ArchivePass? archivePass = null, IGitSyncScheduler? gitSync = null, BackgroundLoader? loader = null) =>
        new(resource, new ToolRegistry(), new FakeStore(), reindexCts: reindexCts, reindexTask: reindexTask,
            archivePass: archivePass, gitSync: gitSync, loader: loader);

    // The returned task completes, with the budget asked for, once Dispose starts to wait.
    private static Task<TimeSpan> NeverEndingDelay(ServerCompositionHandles handles)
    {
        var waiting = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        handles.ShutdownDelay = (budget, _) =>
        {
            waiting.TrySetResult(budget);
            return new TaskCompletionSource().Task;
        };
        return waiting.Task;
    }

    private sealed class Resource(Action? onDispose = null) : IDisposable
    {
        public void Dispose() => onDispose?.Invoke();
    }

    /// <summary>Embeds two texts, as an importer with two files does.</summary>
    private sealed class EmbeddingImporter(IEmbedder embedder) : IImporter
    {
        public string Name => "embedding";
        public bool Detect() => true;
        public ImporterScanResult Scan() => new(0, 0, 0);
        public ImportResult ImportKnowledge() => ImportResult.Empty;

        public ImportResult ImportMemories(string? project = null)
        {
            embedder.Embed("one");
            embedder.Embed("two");
            return new ImportResult(2, 0, []);
        }
    }

    private sealed class LiveSync : IGitSyncScheduler
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => _done.Task;
        public void Finish() => _done.SetResult();
        public GitSyncSchedulerRun? Start() => null;
        public bool Cancelled { get; private set; }
        public bool Disposed { get; private set; }
        public void Cancel() => Cancelled = true;
        public void Dispose() => Disposed = true;
    }

    /// <summary>A background re-index held inside its first Embed call.</summary>
    private sealed class BlockedReindex : IDisposable
    {
        private readonly string _dbPath;

        private BlockedReindex(string dbPath, GatedEmbedder embedder, CancellationTokenSource cts, Task task)
        {
            _dbPath = dbPath;
            Embedder = embedder;
            Cts = cts;
            Task = task;
        }

        public GatedEmbedder Embedder { get; }
        public CancellationTokenSource Cts { get; }
        public Task Task { get; }

        public static async Task<BlockedReindex> StartAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), "tr-shutdown-" + Guid.NewGuid().ToString("N") + ".db");
            using (var conn = SqliteConnection.Open(dbPath))
            {
                MigrationRunner.RunMigrations(conn);
                var store = new SqliteStore(conn);
                for (var i = 0; i < 3; i++)
                    store.InsertWithEmbedding(Tier.Warm, ContentType.Memory,
                        new InsertEntryOpts($"seed {i}"), GatedEmbedder.Vector());
            }

            var embedder = new GatedEmbedder();
            var (_, cts, task) = ServerComposition.MaybeStartBackgroundReindex(
                EmbedderCompatibility.ReindexInBackground, dbPath,
                new ConfigLoader().LoadDefaults().Embedding, () => embedder);
            await System.Threading.Tasks.Task.WhenAny(embedder.Entered, task!);
            Assert.True(embedder.Entered.IsCompleted, "the worker ended without calling Embed");
            return new BlockedReindex(dbPath, embedder, cts!, task!);
        }

        public void Dispose()
        {
            Embedder.Release();
            Task.GetAwaiter().GetResult();
            MsSqliteConnection.ClearAllPools();
            foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); }
                catch (IOException) { }
            }
        }
    }

    private sealed class GatedEmbedder : IEmbedder, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public EmbedderDescriptor Descriptor { get; } = new("local", "new-model", "", 384);
        public Task Entered => _entered.Task;
        public int Calls => Volatile.Read(ref _calls);
        public bool Disposed { get; private set; }
        public void Release() => _release.TrySetResult();

        public float[] Embed(string text)
        {
            Interlocked.Increment(ref _calls);
            _entered.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            return Vector();
        }

        public static float[] Vector()
        {
            var v = new float[384];
            v[0] = 1.0f;
            return v;
        }

        public void Dispose() => Disposed = true;
    }
}
