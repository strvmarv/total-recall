using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Usage;
using Xunit;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Server.Tests;

/// <summary>The loader over fake importers and a fake delay; the docs lock is the real one, on a database file.</summary>
public sealed class BackgroundLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tr-loader-{Guid.NewGuid():N}");
    private readonly Delays _delays = new();
    private readonly StringWriter _errors = new();
    private readonly List<string> _events = new();
    private int _disposed;

    public BackgroundLoaderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private BackgroundLoader Loader(Func<CancellationToken, LoaderWork> open) =>
        new(open, new BackgroundLoaderOptions(_delays.Delay, _errors));

    private void Record(string what)
    {
        lock (_events) _events.Add(what);
    }

    private string[] Events()
    {
        lock (_events) return _events.ToArray();
    }

    private LoaderWork Work(
        IReadOnlyList<IImporter> importers,
        Func<CancellationToken, Task>? usage = null,
        Func<DocsLock?>? acquire = null,
        Action<DocsLock?>? useLock = null,
        Action<CancellationToken>? selfTest = null,
        Func<CancellationToken, Task>? flush = null) => new()
        {
            Importers = importers,
            ScanUsage = usage ?? (_ => { Record("usage"); return Task.CompletedTask; }),
            AcquireDocsLock = acquire,
            UseDocsLock = useLock,
            RunSelfTest = selfTest ?? (_ => Record("selftest")),
            Flush = flush ?? (_ => { Record("flush"); return Task.CompletedTask; }),
            OnDispose = () => Interlocked.Increment(ref _disposed),
        };

    private Importer Tool(string name) => new(name, Record);

    private string Database()
    {
        var path = Path.Combine(_root, "total-recall.db");
        using var conn = SqliteConnection.Open(path, pooling: false);
        MigrationRunner.RunMigrations(conn);
        return path;
    }

    // Only a hang reaches the limit; nothing here takes time.
    private static Task Soon(Task task) => task.WaitAsync(TimeSpan.FromSeconds(60));

    private static async Task RunToEnd(BackgroundLoader loader)
    {
        loader.Start();
        await Soon(loader.Completion);
    }

    [Fact]
    public async Task StepsRunInOrder()
    {
        using var loader = Loader(_ => Work([Tool("a"), Tool("b")]));

        await RunToEnd(loader);

        Assert.Equal(
            ["a memories", "b memories", "usage", "a knowledge", "b knowledge", "selftest", "flush"], Events());
        Assert.Equal(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0), loader.Snapshot());
        Assert.Equal(1, _disposed);
    }

    [Fact]
    public async Task ASecondStart_DoesNothing()
    {
        var opened = 0;
        using var loader = Loader(_ => { opened++; return Work([Tool("a")]); });

        loader.Start();
        await RunToEnd(loader);
        loader.Start();
        await Soon(loader.Completion);

        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task ADeferredSelfTest_IsNeitherRunNorRecorded_AndTheNextProcessRunsIt()
    {
        using var conn = SqliteConnection.Open(Database(), pooling: false);
        var meta = new SqliteStore(conn);
        var runs = 0;
        BackgroundLoader Process() => Loader(_ => Work(
            [Tool("a")],
            selfTest: ct => new SmokeTestGate(
                meta, "4.6.0", _ => { runs++; throw new InvalidOperationException("ran"); },
                failures: new SmokeTestFailureStore(meta, "4.6.0")).RunIfNeeded(ct)));

        using var deferred = Process();
        deferred.Start(deferSelfTest: true);
        await Soon(deferred.Completion);
        Assert.Equal(["a memories", "usage", "a knowledge", "flush"], Events());
        Assert.Equal(0, runs);
        Assert.Null(meta.GetMeta(SmokeTestGate.MetaKey));
        Assert.Null(meta.GetMeta(SmokeTestFailureStore.MetaKey));

        using var next = Process();
        await RunToEnd(next);
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheStartThatBeginsTheRun_DecidesOnTheSelfTest(bool defer)
    {
        using var release = new ManualResetEventSlim();
        var tool = Tool("a");
        tool.Memories = () => { release.Wait(); return ImportResult.Empty; };
        using var loader = Loader(_ => Work([tool]));

        loader.Start(defer);
        loader.Start(!defer);
        release.Set();
        await Soon(loader.Completion);

        Assert.Equal(!defer, Events().Contains("selftest"));
    }

    [Fact]
    public async Task NothingDetected_WithADeferredSelfTest_EndsTheWaitWithTheEndReported()
    {
        using var loader = Loader(_ => Work([]));

        loader.Start(deferSelfTest: true);
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
    }

    [Fact]
    public async Task BeforeStart_NothingWaitsAndNothingIsReported()
    {
        using var loader = Loader(_ => Work([]));

        Assert.True(loader.Completion.IsCompletedSuccessfully);
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));
        Assert.Equal(LoadState.NotStarted, loader.Snapshot().State);
        Assert.Empty(loader.Imported());
        Assert.Empty(_delays.Asked);
    }

    [Fact]
    public async Task AnImporterThatNeverReturns_EndsTheWaitAtThreeSeconds()
    {
        using var release = new ManualResetEventSlim();
        var stuck = Tool("stuck");
        stuck.Memories = () => { release.Wait(); return ImportResult.Empty; };
        using var loader = Loader(_ => Work([stuck]));

        loader.Start();
        var wait = loader.WaitForFirstStepsAsync(CancellationToken.None);

        Assert.False(wait.IsCompleted);
        Assert.Equal([TimeSpan.FromSeconds(3)], _delays.Asked);
        _delays.End(BackgroundLoader.FirstStepsWait);
        await Soon(wait);
        Assert.Equal(new LoadSnapshot(LoadState.Running, LoadStep.Memories, null, null, 0), loader.Snapshot());
        Assert.Empty(loader.Imported());

        release.Set();
        await Soon(loader.Completion);
        Assert.Equal([TimeSpan.FromSeconds(3)], _delays.Asked);
    }

    [Fact]
    public async Task FirstStepsDone_EndsTheWaitBeforeTheDelay()
    {
        using var release = new ManualResetEventSlim();
        var a = Tool("a");
        a.Memories = () => new ImportResult(4, 1, []);
        a.Knowledge = () => { release.Wait(); return new ImportResult(2, 0, [], Chunks: 7); };
        using var loader = Loader(_ => Work([a]));

        loader.Start();
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        Assert.Equal(new LoadSnapshot(LoadState.Running, LoadStep.Knowledge, null, null, 0), loader.Snapshot());
        Assert.Equal([new ImportedByHost("a", 4, 0, null)], loader.Imported());

        release.Set();
        await Soon(loader.Completion);
        Assert.Equal([new ImportedByHost("a", 4, 2, 7)], loader.Imported());
    }

    [Fact]
    public async Task TheUsageScan_IsWaitedForToo()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = new TaskCompletionSource();
        using var loader = Loader(_ => Work([Tool("a")], usage: _ => { entered.SetResult(); return scan.Task; }));

        loader.Start();
        var wait = loader.WaitForFirstStepsAsync(CancellationToken.None);
        await Soon(entered.Task);

        Assert.False(wait.IsCompleted);
        Assert.Equal(LoadStep.Usage, loader.Snapshot().Step);
        scan.SetResult();
        await Soon(wait);
        await Soon(loader.Completion);
    }

    [Fact]
    public async Task ASecondWait_AfterTheDeadline_ReturnsAtOnce()
    {
        using var release = new ManualResetEventSlim();
        var stuck = Tool("stuck");
        stuck.Memories = () => { release.Wait(); return ImportResult.Empty; };
        using var loader = Loader(_ => Work([stuck]));
        loader.Start();
        _delays.End(BackgroundLoader.FirstStepsWait);
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        Assert.Single(_delays.Asked);
        release.Set();
        await Soon(loader.Completion);
    }

    [Fact]
    public async Task ACancelledWait_EndsOnlyThatWait()
    {
        using var release = new ManualResetEventSlim();
        var stuck = Tool("stuck");
        stuck.Memories = () => { release.Wait(); return ImportResult.Empty; };
        using var loader = Loader(_ => Work([stuck]));
        using var cts = new CancellationTokenSource();
        loader.Start();
        var given = loader.WaitForFirstStepsAsync(cts.Token);
        var other = loader.WaitForFirstStepsAsync(CancellationToken.None);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(given));
        Assert.False(other.IsCompleted);
        release.Set();
        await Soon(other);
        await Soon(loader.Completion);
        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
    }

    [Fact]
    public async Task AFailingStep_IsCounted_AndTheNextRuns()
    {
        using var loader = Loader(_ => Work(
            [Tool("a")], usage: _ => throw new InvalidOperationException("no transcripts")));

        await RunToEnd(loader);

        Assert.Equal(["a memories", "a knowledge", "selftest", "flush"], Events());
        Assert.Equal(new LoadSnapshot(LoadState.Failed, LoadStep.SelfTest, null, null, 1), loader.Snapshot());
        Assert.Contains("no transcripts", _errors.ToString());
    }

    [Fact]
    public async Task AFailingSelfTestStep_IsCounted_AndTheFlushRuns()
    {
        using var loader = Loader(_ => Work([], selfTest: _ => throw new InvalidOperationException("broken")));

        await RunToEnd(loader);

        Assert.Equal(["usage", "flush"], Events());
        Assert.Equal(1, loader.Snapshot().Errors);
        Assert.Equal(LoadState.Failed, loader.Snapshot().State);
    }

    [Fact]
    public async Task AFailingImporter_StopsOnlyItself_AndEachErrorCounts()
    {
        var blind = Tool("blind");
        blind.DetectResult = () => throw new IOException("cannot look");
        var broken = Tool("broken");
        broken.Memories = () => throw new IOException("cannot read");
        var partial = Tool("partial");
        partial.Memories = () => new ImportResult(1, 0, ["x.md: bad", "y.md: worse"]);
        partial.Knowledge = () => throw new IOException("cannot embed");
        var good = Tool("good");
        using var loader = Loader(_ => Work([blind, broken, partial, good]));

        await RunToEnd(loader);

        Assert.Equal(5, loader.Snapshot().Errors);
        Assert.Equal(LoadState.Failed, loader.Snapshot().State);
        Assert.Equal(
            [new ImportedByHost("partial", 1, 0, null), new ImportedByHost("good", 0, 0, null)], loader.Imported());
        Assert.DoesNotContain("blind memories", Events());
        Assert.DoesNotContain("blind knowledge", Events());
        Assert.Contains("good knowledge", Events());
        foreach (var text in new[] { "cannot look", "cannot read", "x.md: bad", "y.md: worse", "cannot embed" })
            Assert.Contains(text, _errors.ToString());
    }

    [Fact]
    public async Task Detect_RunsOncePerImporter_AndAnAbsentToolIsLeftOut()
    {
        var a = Tool("a");
        var absent = Tool("absent");
        absent.DetectResult = () => false;
        using var loader = Loader(_ => Work([a, absent]));

        await RunToEnd(loader);

        Assert.Equal(1, a.DetectCalls);
        Assert.Equal(1, absent.DetectCalls);
        Assert.Equal(["a memories", "usage", "a knowledge", "selftest", "flush"], Events());
        Assert.Equal(["a"], loader.Imported().Select(i => i.Name));
    }

    [Fact]
    public async Task ATimedOutEmbedder_IsAnError_NotACancel()
    {
        var a = Tool("a");
        a.Memories = () => throw new TaskCanceledException("the embedder timed out");
        using var loader = Loader(_ => Work([a]));

        await RunToEnd(loader);

        Assert.Equal(LoadState.Failed, loader.Snapshot().State);
        Assert.Equal(1, loader.Snapshot().Errors);
        Assert.Contains("selftest", Events());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelMidImport_IsNoError(bool inKnowledge)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Tool("a");
        var loader = Loader(ct =>
        {
            ImportResult UntilCancelled()
            {
                entered.SetResult();
                ct.WaitHandle.WaitOne();
                throw new ImportStoppedException(ImportStopReason.Cancelled);
            }
            if (inKnowledge) a.Knowledge = UntilCancelled;
            else a.Memories = UntilCancelled;
            return Work([a, Tool("b")]);
        });
        loader.Start();
        await Soon(entered.Task);

        loader.Dispose();
        await Soon(loader.Completion);

        Assert.Equal(LoadState.Cancelled, loader.Snapshot().State);
        Assert.Equal(0, loader.Snapshot().Errors);
        Assert.DoesNotContain("b knowledge", Events());
        Assert.DoesNotContain("selftest", Events());
        Assert.DoesNotContain("flush", Events());
        Assert.Equal("", _errors.ToString());
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));
        loader.Dispose();
        Assert.Equal(1, _disposed);
    }

    [Fact]
    public async Task Dispose_DoesNotWait()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = Tool("stuck");
        stuck.Memories = () => { entered.SetResult(); release.Wait(); return ImportResult.Empty; };
        var loader = Loader(_ => Work([stuck]));
        loader.Start();
        await Soon(entered.Task);

        loader.Dispose();

        Assert.False(loader.Completion.IsCompleted);
        Assert.Equal(0, _disposed);
        release.Set();
        await Soon(loader.Completion);
        Assert.Equal(LoadState.Cancelled, loader.Snapshot().State);
        Assert.DoesNotContain("usage", Events());
        Assert.Equal(1, _disposed);
    }

    [Fact]
    public async Task Dispose_DoesNotRunTheCancelledWorkOnItsOwnThread()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = Loader(_ => Work([], usage: ct =>
        {
            var end = new TaskCompletionSource();
            ct.Register(() => { release.Wait(); end.SetCanceled(ct); });
            entered.SetResult();
            return end.Task;
        }));
        loader.Start();
        await Soon(entered.Task);

        var dispose = Task.Run(loader.Dispose);
        try
        {
            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(loader.Completion.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        await Soon(loader.Completion);
        Assert.Equal(LoadState.Cancelled, loader.Snapshot().State);
    }

    [Fact]
    public async Task AHeldLock_Waits_ThenImportsWhatIsMissing()
    {
        var db = Database();
        var other = DocsLock.TryAcquire(db)!;
        var used = new List<bool>();
        using var loader = Loader(_ => Work(
            [Tool("a")], acquire: () => DocsLock.TryAcquire(db), useLock: l => used.Add(l is not null)));

        loader.Start();
        await Soon(_delays.RetryAsked.WaitAsync());

        Assert.Equal(new LoadSnapshot(LoadState.Waiting, LoadStep.Knowledge, null, null, 0), loader.Snapshot());
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30)], _delays.Asked);
        Assert.DoesNotContain("a knowledge", Events());

        _delays.End(BackgroundLoader.LockRetry);
        await Soon(_delays.RetryAsked.WaitAsync());
        other.Dispose();
        _delays.End(BackgroundLoader.LockRetry);
        await Soon(loader.Completion);

        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Single(Events(), "a knowledge");
        Assert.Equal([true, false], used);
    }

    [Fact]
    public async Task ACancelWhileWaitingForTheLock_EndsTheLoader()
    {
        var db = Database();
        using var other = DocsLock.TryAcquire(db)!;
        var loader = Loader(_ => Work([Tool("a")], acquire: () => DocsLock.TryAcquire(db)));
        loader.Start();
        await Soon(_delays.RetryAsked.WaitAsync());

        loader.Dispose();
        await Soon(loader.Completion);

        Assert.Equal(LoadState.Cancelled, loader.Snapshot().State);
        Assert.Equal(0, loader.Snapshot().Errors);
    }

    [Fact]
    public async Task TheLock_IsGivenBackBeforeTheSelfTest()
    {
        var db = Database();
        var heldDuringImport = false;
        var freeInSelfTest = false;
        DocsLock? used = null;
        bool IsFree()
        {
            using var taken = DocsLock.TryAcquire(db);
            return taken is not null;
        }
        var a = Tool("a");
        a.Knowledge = () => { heldDuringImport = used is not null && !IsFree(); return ImportResult.Empty; };
        using var loader = Loader(_ => Work(
            [a], acquire: () => DocsLock.TryAcquire(db), useLock: l => used = l,
            selfTest: _ => freeInSelfTest = used is null && IsFree()));

        await RunToEnd(loader);

        Assert.True(heldDuringImport);
        Assert.True(freeInSelfTest);
    }

    [Fact]
    public async Task ALostLock_GoesBackToWaiting_AndCountsNoError()
    {
        var db = Database();
        var attempts = 0;
        var used = new List<bool>();
        var first = Tool("first");
        first.Knowledge = () => ++attempts == 1
            ? new ImportResult(3, 0, ["x.md: bad"], Chunks: 5)
            : new ImportResult(1, 3, []);
        var second = Tool("second");
        second.Knowledge = () => attempts == 1
            ? throw new ImportStoppedException(ImportStopReason.LockLost)
            : ImportResult.Empty;
        using var loader = Loader(_ => Work(
            [first, second], acquire: () => DocsLock.TryAcquire(db), useLock: l => used.Add(l is not null)));

        loader.Start();
        await Soon(_delays.RetryAsked.WaitAsync());

        Assert.Equal(new LoadSnapshot(LoadState.Waiting, LoadStep.Knowledge, null, null, 0), loader.Snapshot());
        Assert.Equal([true, false], used);
        using (var free = DocsLock.TryAcquire(db)) Assert.NotNull(free);

        _delays.End(BackgroundLoader.LockRetry);
        await Soon(loader.Completion);

        Assert.Equal(
            ["first knowledge", "second knowledge", "first knowledge", "second knowledge"],
            Events().Where(e => e.EndsWith("knowledge", StringComparison.Ordinal)));
        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Equal(0, loader.Snapshot().Errors);
        // what the first attempt stored is still imported by this process
        Assert.Equal(new ImportedByHost("first", 0, 4, 5), loader.Imported()[0]);
    }

    [Fact]
    public async Task ALostLock_KeepsTheErrorsOfEarlierSteps()
    {
        var db = Database();
        var attempts = 0;
        var a = Tool("a");
        a.Memories = () => new ImportResult(0, 0, ["m.md: bad"]);
        a.Knowledge = () => ++attempts == 1
            ? throw new ImportStoppedException(ImportStopReason.LockLost)
            : ImportResult.Empty;
        using var loader = Loader(_ => Work([a], acquire: () => DocsLock.TryAcquire(db)));

        loader.Start();
        await Soon(_delays.RetryAsked.WaitAsync());
        _delays.End(BackgroundLoader.LockRetry);
        await Soon(loader.Completion);

        Assert.Equal(1, loader.Snapshot().Errors);
        Assert.Equal(LoadState.Failed, loader.Snapshot().State);
    }

    [Theory]
    [InlineData(5)] // SQLITE_BUSY
    [InlineData(6)] // SQLITE_LOCKED
    public async Task ABusyDatabase_IsAskedAgain_AndCountsNoError(int code)
    {
        var db = Database();
        var asks = 0;
        using var loader = Loader(_ => Work([Tool("a")], acquire: () => ++asks switch
        {
            1 => null,
            2 => throw new SqliteException("the database is in use", code),
            _ => DocsLock.TryAcquire(db),
        }));

        loader.Start();
        await Soon(_delays.RetryAsked.WaitAsync());
        _delays.End(BackgroundLoader.LockRetry);
        await Soon(Task.WhenAny(_delays.RetryAsked.WaitAsync(), loader.Completion));

        Assert.Equal(new LoadSnapshot(LoadState.Waiting, LoadStep.Knowledge, null, null, 0), loader.Snapshot());
        Assert.Contains("the database is in use", _errors.ToString());

        _delays.End(BackgroundLoader.LockRetry);
        await Soon(loader.Completion);

        Assert.Equal(3, asks);
        Assert.Contains("a knowledge", Events());
        Assert.Equal(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0), loader.Snapshot());
    }

    [Fact]
    public async Task ALockThatCannotBeAskedFor_IsOneError_AndTheSelfTestRuns()
    {
        using var loader = Loader(_ => Work(
            [Tool("a")], acquire: () => throw new IOException("no such file")));

        await RunToEnd(loader);

        Assert.Equal(["a memories", "usage", "selftest", "flush"], Events());
        Assert.Equal(1, loader.Snapshot().Errors);
        Assert.Contains("no such file", _errors.ToString());
    }

    [Fact]
    public async Task ACollectionThatIsGone_IsNoFailure()
    {
        var docs = Tool("docs");
        docs.Knowledge = () => throw new ImportStoppedException(ImportStopReason.CollectionGone);
        using var loader = Loader(_ => Work([docs, Tool("b")]));

        await RunToEnd(loader);

        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Equal(0, loader.Snapshot().Errors);
        Assert.Contains("docs", _errors.ToString());
        Assert.Contains("b knowledge", Events());
        Assert.Contains("selftest", Events());
    }

    [Fact]
    public async Task NothingDetected_TakesNoLock_AndCompletes()
    {
        var asked = 0;
        var absent = Tool("absent");
        absent.DetectResult = () => false;
        using var loader = Loader(_ => Work([absent], acquire: () => { asked++; return null; }));

        await RunToEnd(loader);

        Assert.Equal(0, asked);
        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Empty(loader.Imported());
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public async Task NothingToDo_IsCompletedAsSoonAsTheWaitEnds()
    {
        for (var i = 0; i < 200; i++)
        {
            var absent = Tool("absent");
            absent.DetectResult = () => false;
            using var loader = Loader(_ => new LoaderWork { Importers = [absent] });

            loader.Start();
            await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

            Assert.Equal(LoadState.Completed, loader.Snapshot().State);
            await Soon(loader.Completion);
        }
    }

    [Fact]
    public async Task NothingDetected_ASlowSelfTest_DoesNotHoldTheWait()
    {
        using var release = new ManualResetEventSlim();
        using var loader = Loader(_ => Work([], selfTest: _ => release.Wait()));

        loader.Start();
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        Assert.Equal(new LoadSnapshot(LoadState.Running, LoadStep.SelfTest, null, null, 0), loader.Snapshot());
        release.Set();
        await Soon(loader.Completion);
    }

    [Fact]
    public async Task NothingToDo_ASlowFlush_DoesNotHoldTheWait()
    {
        var sent = new TaskCompletionSource();
        using var loader = Loader(_ => new LoaderWork { Importers = [], Flush = _ => sent.Task });

        loader.Start();
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));

        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        sent.SetResult();
        await Soon(loader.Completion);
    }

    [Fact]
    public async Task WorkWithoutOptionalParts_Completes()
    {
        using var loader = Loader(_ => new LoaderWork { Importers = [Tool("a")] });

        await RunToEnd(loader);

        Assert.Equal(["a memories", "a knowledge"], Events());
        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
    }

    [Fact]
    public async Task OpenThrows_IsReportedAsFailed_AndTheWaitEnds()
    {
        using var loader = Loader(_ => throw new InvalidOperationException("no database"));

        loader.Start();
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));
        await Soon(loader.Completion);

        Assert.True(loader.Completion.IsCompletedSuccessfully);
        Assert.Equal(new LoadSnapshot(LoadState.Failed, LoadStep.Memories, null, null, 1), loader.Snapshot());
        Assert.Contains("no database", _errors.ToString());
    }

    [Fact]
    public async Task DisposeBeforeStart_ThenStart_RunsNothing()
    {
        var opened = 0;
        var loader = Loader(_ => { opened++; return Work([]); });

        loader.Dispose();
        loader.Start();
        await Soon(loader.WaitForFirstStepsAsync(CancellationToken.None));
        await Soon(loader.Completion);

        Assert.Equal(0, opened);
        Assert.Empty(_delays.Asked);
        Assert.Equal(LoadState.NotStarted, loader.Snapshot().State);
    }

    [Fact]
    public async Task ProgressIsKnownOnlyInTheKnowledgeStep()
    {
        var seen = new List<LoadSnapshot>();
        BackgroundLoader loader = null!;
        void Look() => seen.Add(loader.Snapshot());
        var docs = new ReportingImporter("docs", Record);
        docs.Memories = () => { Look(); return ImportResult.Empty; };
        docs.Knowledge = () =>
        {
            Look();
            docs.Progress!(0, 2);
            Look();
            docs.Progress!(1, 2);
            Look();
            return ImportResult.Empty;
        };
        loader = Loader(_ => Work([docs], selfTest: _ => Look()));

        await RunToEnd(loader);
        Look();

        Assert.Equal(
            [
                new(LoadState.Running, LoadStep.Memories, null, null, 0),
                new(LoadState.Running, LoadStep.Knowledge, null, null, 0),
                new(LoadState.Running, LoadStep.Knowledge, 0, 2, 0),
                new(LoadState.Running, LoadStep.Knowledge, 1, 2, 0),
                new(LoadState.Running, LoadStep.SelfTest, null, null, 0),
                new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0),
            ],
            seen);
        loader.Dispose();
    }

    [Fact]
    public async Task TheEndIsReported_BeforeTheFlush_WhoseFailureIsOnlyLogged()
    {
        LoadState? during = null;
        BackgroundLoader loader = null!;
        loader = Loader(_ => Work([], flush: _ =>
        {
            during = loader.Snapshot().State;
            throw new InvalidOperationException("cortex says no");
        }));

        await RunToEnd(loader);

        Assert.Equal(LoadState.Completed, during);
        Assert.Equal(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0), loader.Snapshot());
        Assert.Contains("cortex says no", _errors.ToString());
        Assert.Equal(1, _disposed);
        loader.Dispose();
    }

    [Fact]
    public async Task ACancelDuringTheFlush_KeepsTheEnd_AndLogsNothing()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = Loader(_ => Work([], flush: ct =>
        {
            entered.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }));
        loader.Start();
        await Soon(entered.Task);

        loader.Dispose();
        await Soon(loader.Completion);

        Assert.Equal(LoadState.Completed, loader.Snapshot().State);
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public async Task TheTimersScan_IsSkippedWhileAnotherRuns()
    {
        var gate = new UsageScanGate();
        var answer = new TaskCompletionSource();
        var ran = new List<string>();
        Task Scan(string name)
        {
            ran.Add(name);
            return Task.CompletedTask;
        }
        var first = gate.RunAsync(_ => { ran.Add("first"); return answer.Task; }, CancellationToken.None);

        await Soon(gate.RunIfFreeAsync(_ => Scan("timer"), CancellationToken.None));
        var second = gate.RunAsync(_ => Scan("second"), CancellationToken.None);

        Assert.Equal(["first"], ran);
        Assert.False(second.IsCompleted);
        answer.SetResult();
        await Soon(first);
        await Soon(second);
        await Soon(gate.RunIfFreeAsync(_ => Scan("timer"), CancellationToken.None));
        Assert.Equal(["first", "second", "timer"], ran);
    }

    [Fact]
    public async Task AScanThatThrows_LeavesTheGateFree()
    {
        var gate = new UsageScanGate();
        var ran = false;

        await Assert.ThrowsAsync<IOException>(() => gate.RunAsync(_ => throw new IOException(), default));
        await Assert.ThrowsAsync<IOException>(() => gate.RunIfFreeAsync(_ => throw new IOException(), default));
        await Soon(gate.RunIfFreeAsync(_ => { ran = true; return Task.CompletedTask; }, default));

        Assert.True(ran);
    }

    private class Importer(string name, Action<string> record) : IImporter
    {
        public Func<bool> DetectResult { get; set; } = () => true;
        public Func<ImportResult> Memories { get; set; } = () => ImportResult.Empty;
        public Func<ImportResult> Knowledge { get; set; } = () => ImportResult.Empty;
        public int DetectCalls { get; private set; }

        public string Name => name;

        public bool Detect()
        {
            DetectCalls++;
            return DetectResult();
        }

        public ImporterScanResult Scan() => new(0, 0, 0);

        public ImportResult ImportMemories(string? project = null)
        {
            record(name + " memories");
            return Memories();
        }

        public ImportResult ImportKnowledge()
        {
            record(name + " knowledge");
            return Knowledge();
        }
    }

    private sealed class ReportingImporter(string name, Action<string> record) : Importer(name, record), IReportsProgress
    {
        public Action<int, int>? Progress { get; set; }
    }

    /// <summary>Delays that end when the test says so, or when they are cancelled.</summary>
    private sealed class Delays
    {
        private readonly List<(TimeSpan Time, TaskCompletionSource End)> _all = new();

        /// <summary>Released once per lock retry asked for.</summary>
        public SemaphoreSlim RetryAsked { get; } = new(0);

        public TimeSpan[] Asked
        {
            get { lock (_all) return _all.Select(d => d.Time).ToArray(); }
        }

        public Task Delay(TimeSpan time, CancellationToken ct)
        {
            var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => end.TrySetCanceled(ct));
            lock (_all) _all.Add((time, end));
            if (time == BackgroundLoader.LockRetry) RetryAsked.Release();
            return end.Task;
        }

        public void End(TimeSpan time)
        {
            lock (_all)
            {
                foreach (var delay in _all.Where(d => d.Time == time)) delay.End.TrySetResult();
            }
        }
    }
}
