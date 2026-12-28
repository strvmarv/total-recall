using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;

namespace TotalRecall.Server;

/// <summary>
/// What one run of the <see cref="BackgroundLoader"/> needs, over a connection and an embedder of its own because the
/// server's connection is not safe to share between threads. Built on the loader's thread and disposed when it ends.
/// A part that is null does not exist in this storage mode.
/// </summary>
public sealed class LoaderWork : IDisposable
{
    private int _disposed;

    /// <summary>In the order they run; project docs last, because they take longest.</summary>
    public required IReadOnlyList<IImporter> Importers { get; init; }

    public Func<CancellationToken, Task>? ScanUsage { get; init; }

    /// <summary>
    /// Asks for the docs lock once; its answer is null while another importer has it. A busy database may throw.
    /// </summary>
    public Func<DocsLock?>? AcquireDocsLock { get; init; }

    /// <summary>
    /// Told the lock before the knowledge import and null after it, so that what the importers write is stored only
    /// while the lock is held (<see cref="SqliteImportWriter.HoldsLock"/>).
    /// </summary>
    public Action<DocsLock?>? UseDocsLock { get; init; }

    /// <summary>Null also when no self-test is due, so that a run with nothing to do is over at once.</summary>
    public Action<CancellationToken>? RunSelfTest { get; init; }

    /// <summary>Sends to Cortex what the imports queued.</summary>
    public Func<CancellationToken, Task>? Flush { get; init; }

    public Action? OnDispose { get; init; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) OnDispose?.Invoke();
    }
}
