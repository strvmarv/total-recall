using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;

namespace TotalRecall.Server;

public enum LoadState
{
    NotStarted,
    Running,

    /// <summary>Another importer holds the docs lock.</summary>
    Waiting,

    Completed,

    /// <summary>Ended, but a step threw or something could not be imported.</summary>
    Failed,

    /// <summary>The server closed first.</summary>
    Cancelled,
}

/// <summary>The steps, in the order they run.</summary>
public enum LoadStep { Memories, Usage, Knowledge, SelfTest }

/// <param name="Done">Project-docs files looked at; known only while they are imported.</param>
/// <param name="Total">Project-docs files found; known only while they are imported.</param>
/// <param name="Errors">How many files or steps failed.</param>
public sealed record LoadSnapshot(LoadState State, LoadStep Step, int? Done, int? Total, int Errors);

/// <summary>What this process imported from one tool so far.</summary>
public sealed record ImportedByHost(string Name, int Memories, int Knowledge, int? KnowledgeChunks);

/// <summary>What <c>session_start</c> and <c>status</c> see of the loader.</summary>
public interface IBackgroundLoader
{
    /// <summary>Starts the one run and returns at once. A later call does nothing. Never throws.</summary>
    /// <param name="deferSelfTest">
    /// Leaves the self-test for a later server process: this run neither runs nor records it (#184). Only the call that
    /// starts the run counts.
    /// </param>
    void Start(bool deferSelfTest = false);

    /// <summary>
    /// Ends when the memories and usage steps are done or <see cref="BackgroundLoader.FirstStepsWait"/> has passed
    /// since the start, so a later call does not wait again. With no knowledge to import and no self-test to run it
    /// ends with the run's end already reported. <paramref name="ct"/> ends this wait only.
    /// </summary>
    Task WaitForFirstStepsAsync(CancellationToken ct);

    LoadSnapshot Snapshot();

    /// <summary>
    /// The tools whose memories step finished, in importer order. The counts are those of the imports that ran to
    /// their end: what an importer had stored when it lost the docs lock is not in them, because it could not report
    /// it and the next attempt skips it as already there.
    /// </summary>
    IReadOnlyList<ImportedByHost> Imported();
}

/// <summary>The clock and the log of the loader; the defaults are the real ones.</summary>
public sealed record BackgroundLoaderOptions(
    Func<TimeSpan, CancellationToken, Task>? Delay = null, TextWriter? Errors = null);

/// <summary>
/// Runs behind <c>session_start</c> what can take minutes: the imports from other tools, the usage scan, the project
/// docs and the self-test. A step that fails is logged and counted and does not stop the next. Closing the server
/// ends the run between two embeddings; nothing that happens after the cancel counts as an error, because an import
/// that was stopped is not a failed one.
/// </summary>
/// <param name="open">Builds the work on the loader's thread, so that opening it does not hold up the caller.</param>
public sealed class BackgroundLoader(Func<CancellationToken, LoaderWork> open, BackgroundLoaderOptions? options = null)
    : IBackgroundLoader, IDisposable
{
    public static readonly TimeSpan FirstStepsWait = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(30);

    private const string LogPrefix = "[total-recall] background loading: ";

    private readonly Func<CancellationToken, LoaderWork> _open = open ?? throw new ArgumentNullException(nameof(open));
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = options?.Delay ?? Task.Delay;

    // never disposed, because the run outlives Dispose
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _firstSteps = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // everything below is read and written under _gate only
    private readonly object _gate = new();
    private readonly List<Tool> _tools = new();
    private LoadSnapshot _now = new(LoadState.NotStarted, LoadStep.Memories, null, null, 0);
    private Task? _run;
    private Task _firstStepsOrDeadline = Task.CompletedTask;
    private bool _disposed;

    /// <summary>A tool that is there, and what came from it once its memories step finished.</summary>
    private sealed class Tool(IImporter importer)
    {
        public IImporter Importer { get; } = importer;
        public ImportedByHost? Imported { get; set; }
    }

    /// <summary>The run, its work disposed. Completed before <see cref="Start"/>; never faults.</summary>
    public Task Completion
    {
        get { lock (_gate) return _run ?? Task.CompletedTask; }
    }

    public void Start(bool deferSelfTest = false)
    {
        lock (_gate)
        {
            if (_disposed || _run is not null) return;
            var ct = _cts.Token;
            _now = _now with { State = LoadState.Running };
            _firstStepsOrDeadline = Task.WhenAny(_firstSteps.Task, DeadlineAsync(ct));
            _run = Task.Run(() => RunAsync(deferSelfTest, ct));
        }
    }

    public Task WaitForFirstStepsAsync(CancellationToken ct)
    {
        lock (_gate) return _firstStepsOrDeadline.WaitAsync(ct);
    }

    public LoadSnapshot Snapshot()
    {
        lock (_gate) return _now;
    }

    public IReadOnlyList<ImportedByHost> Imported()
    {
        lock (_gate) return _tools.Select(t => t.Imported).OfType<ImportedByHost>().ToArray();
    }

    /// <summary>Cancels the run and does not wait for it: the shutdown awaits <see cref="Completion"/>.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        // Cancel() would run what waits on the token, the rest of the run included, on this thread.
        _ = _cts.CancelAsync();
    }

    private async Task DeadlineAsync(CancellationToken ct)
    {
        try
        {
            await _delay(FirstStepsWait, ct).ConfigureAwait(false);
        }
        catch
        {
            // a wait that cannot be timed must not hold up the answer
        }
    }

    private async Task RunAsync(bool deferSelfTest, CancellationToken ct)
    {
        LoaderWork? work = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            work = _open(ct);

            ImportMemories(work.Importers, ct);

            Enter(LoadState.Running, LoadStep.Usage);
            if (work.ScanUsage is { } scan)
                await StepAsync("the usage scan failed", () => scan(ct), ct).ConfigureAwait(false);

            // The wait is released only where something is still to do, and after that step is entered: an answer
            // built at once would otherwise report a loader that has nothing left to load.
            Enter(LoadState.Running, LoadStep.Knowledge);
            if (HasTools()) _firstSteps.TrySetResult();
            await StepAsync("the knowledge import failed", () => ImportKnowledgeAsync(work, ct), ct)
                .ConfigureAwait(false);

            Enter(LoadState.Running, LoadStep.SelfTest);
            if (!deferSelfTest && work.RunSelfTest is { } selfTest)
            {
                _firstSteps.TrySetResult();
                await StepAsync("the self-test failed", () => { selfTest(ct); return Task.CompletedTask; }, ct)
                    .ConfigureAwait(false);
            }

            End();
            _firstSteps.TrySetResult();
            await FlushAsync(work, ct).ConfigureAwait(false);
        }
        catch when (ct.IsCancellationRequested)
        {
            Update(now => now with { State = LoadState.Cancelled, Done = null, Total = null });
        }
        catch (Exception ex)
        {
            Fail("it could not run", ex);
            End();
        }
        finally
        {
            _firstSteps.TrySetResult();
            try
            {
                work?.Dispose();
            }
            catch (Exception ex)
            {
                Log("could not close its database or embedder", ex);
            }
        }
    }

    private bool HasTools()
    {
        lock (_gate) return _tools.Count > 0;
    }

    private async Task StepAsync(string failure, Func<Task> step, CancellationToken ct)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Fail(failure, ex);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void ImportMemories(IReadOnlyList<IImporter> importers, CancellationToken ct)
    {
        foreach (var importer in importers)
        {
            try
            {
                if (importer.Detect())
                {
                    var tool = new Tool(importer);
                    lock (_gate) _tools.Add(tool);
                    // The importers always get the "global memories" path; see docs/TODO.md, "Pass the detected
                    // project to the host importers".
                    var result = importer.ImportMemories(project: null);
                    CountErrors(importer, result);
                    lock (_gate) tool.Imported = new ImportedByHost(importer.Name, result.Imported, 0, null);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Fail($"the memories of {importer.Name} failed", ex);
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    private async Task ImportKnowledgeAsync(LoaderWork work, CancellationToken ct)
    {
        Tool[] tools;
        lock (_gate) tools = _tools.ToArray();
        if (tools.Length == 0) return;
        if (work.AcquireDocsLock is not { } acquire)
        {
            ImportKnowledge(tools, ct);
            return;
        }

        while (true)
        {
            if (Ask(acquire) is { } held)
            {
                Enter(LoadState.Running, LoadStep.Knowledge);
                var errorsBefore = Snapshot().Errors;
                try
                {
                    work.UseDocsLock?.Invoke(held);
                    ImportKnowledge(tools, ct);
                    return;
                }
                catch (ImportStoppedException ex) when (ex.Reason == ImportStopReason.LockLost)
                {
                    Log("another server took over the knowledge import; waiting for it");
                    // The next attempt meets the same bad files again.
                    Update(now => now with { Errors = errorsBefore });
                }
                finally
                {
                    work.UseDocsLock?.Invoke(null);
                    held.Dispose();
                }
            }
            Enter(LoadState.Waiting, LoadStep.Knowledge);
            await _delay(LockRetry, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// A database that stays busy counts as a held lock: one bad moment, perhaps after hours of waiting, must not end
    /// the import for the life of the process.
    /// </summary>
    private DocsLock? Ask(Func<DocsLock?> acquire)
    {
        try
        {
            return acquire();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY, SQLITE_LOCKED
        {
            Log("the database is busy; asking for the docs lock again later", ex);
            return null;
        }
    }

    private void ImportKnowledge(Tool[] tools, CancellationToken ct)
    {
        foreach (var tool in tools)
        {
            var importer = tool.Importer;
            try
            {
                if (importer is IReportsProgress reporter)
                    reporter.Progress = (done, total) => Update(now => now with { Done = done, Total = total });
                var result = importer.ImportKnowledge();
                CountErrors(importer, result);
                Add(tool, result);
            }
            catch (ImportStoppedException ex) when (ex.Reason == ImportStopReason.CollectionGone)
            {
                Log($"the collection of {importer.Name} was removed; its import ends here");
            }
            catch (Exception ex) when (
                !ct.IsCancellationRequested && ex is not ImportStoppedException { Reason: ImportStopReason.LockLost })
            {
                Fail($"the knowledge of {importer.Name} failed", ex);
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Adds, because after a lost lock an importer runs again and skips what it stored the first time.</summary>
    private void Add(Tool tool, ImportResult result)
    {
        lock (_gate)
        {
            if (tool.Imported is not { } so) return;
            tool.Imported = so with
            {
                Knowledge = so.Knowledge + result.Imported,
                KnowledgeChunks = result.Chunks is { } chunks ? (so.KnowledgeChunks ?? 0) + chunks : so.KnowledgeChunks,
            };
        }
    }

    /// <summary>After the end is reported: a slow or absent Cortex is not something still loading.</summary>
    private async Task FlushAsync(LoaderWork work, CancellationToken ct)
    {
        if (work.Flush is not { } flush) return;
        try
        {
            await flush(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log("could not send to Cortex what was imported", ex);
        }
    }

    private void Update(Func<LoadSnapshot, LoadSnapshot> change)
    {
        lock (_gate) _now = change(_now);
    }

    private void Enter(LoadState state, LoadStep step) =>
        Update(now => new LoadSnapshot(state, step, null, null, now.Errors));

    private void End() =>
        Update(now => now with
        {
            State = now.Errors > 0 ? LoadState.Failed : LoadState.Completed, Done = null, Total = null,
        });

    private void CountErrors(IImporter importer, ImportResult result)
    {
        foreach (var error in result.Errors) Log($"{importer.Name}: {error}");
        Update(now => now with { Errors = now.Errors + result.Errors.Count });
    }

    private void Fail(string what, Exception ex)
    {
        Log(what, ex);
        Update(now => now with { Errors = now.Errors + 1 });
    }

    private void Log(string what, Exception? ex = null)
    {
        try
        {
            var writer = options?.Errors ?? Console.Error;
            if (ex is null) writer.WriteLine(LogPrefix + what);
            else ExceptionLogger.LogChain(writer, LogPrefix + what, ex);
        }
        catch
        {
            // nowhere left to report it
        }
    }
}
