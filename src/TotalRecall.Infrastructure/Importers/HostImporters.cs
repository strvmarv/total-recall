using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>The one list of the tools that can be imported from.</summary>
public static class HostImporters
{
    /// <summary>Project docs last, after the tools' own memories and knowledge. Empty when imports are off.</summary>
    public static IReadOnlyList<IImporter> Create(
        IStore store, IEmbedder embedder, IVectorSearch vectors, IImportLog importLog, IImportWriter writer)
    {
        var index = new HierarchicalIndex(store, embedder, vectors, writer);
        var docs = new FileIngester(index, new IngestValidator(embedder, vectors, store));
        return ImportSwitch.Apply<IImporter>(
        [
            new ClaudeCodeImporter(store, embedder, vectors, importLog, writer: writer),
            new CopilotCliImporter(store, embedder, vectors, importLog, writer: writer),
            new CursorImporter(store, embedder, vectors, importLog, writer: writer),
            new ClineImporter(store, embedder, vectors, importLog, writer: writer),
            new OpenCodeImporter(store, embedder, vectors, importLog, writer: writer),
            new HermesImporter(store, embedder, vectors, importLog, writer: writer),
            new ProjectDocsImporter(docs, index, importLog),
        ]);
    }
}

/// <summary>
/// One import that a person asked for. It may run beside a server's background import, so it stores through the same
/// writer and imports knowledge only under the same docs lock. Memories need no lock: their ids come from their
/// content, so two importers cannot store one twice. Import them for every tool before any knowledge, because once the
/// lock is taken the writer refuses everything when the lock is lost.
/// </summary>
/// <param name="acquireDocsLock">
/// Null means that knowledge is imported without a lock, for a test whose importers store nothing.
/// </param>
/// <param name="close">Releases what the importers work over; <see cref="Dispose"/> runs it after the lock.</param>
public sealed class HostImportSession(
    IReadOnlyList<IImporter> importers, Func<DocsLock?>? acquireDocsLock = null, Action? close = null) : IDisposable
{
    /// <summary>What the person is told when knowledge was left out.</summary>
    public const string KnowledgeSkippedNote =
        "Another total-recall server is importing knowledge into this database. Memories were imported; "
        + "knowledge was skipped. Try again later.";

    private DocsLock? _lock;

    public IReadOnlyList<IImporter> Importers { get; } = importers ?? throw new ArgumentNullException(nameof(importers));

    /// <summary>Whether the lock was held elsewhere, or was lost on the way. What was stored before stays.</summary>
    public bool KnowledgeSkipped { get; private set; }

    /// <summary>
    /// The production session, over a connection of its own to <paramref name="dbPath"/>, brought up to date. It owns
    /// <paramref name="embedder"/> from here on, also when this fails.
    /// </summary>
    /// <param name="queueForCortex">
    /// Set where the background import queues what it stores: it skips what is already here, so an entry stored
    /// without its queue row would never reach Cortex.
    /// </param>
    public static HostImportSession Open(string dbPath, IEmbedder embedder, bool queueForCortex = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(dbPath);
        ArgumentNullException.ThrowIfNull(embedder);
        Microsoft.Data.Sqlite.SqliteConnection? conn = null;
        void Close()
        {
            try { (embedder as IDisposable)?.Dispose(); }
            finally { conn?.Dispose(); }
        }

        try
        {
            conn = SqliteConnection.Open(dbPath);
            MigrationRunner.RunMigrations(conn);
            var store = new SqliteStore(conn);
            var writer = new SqliteImportWriter(store, queueForCortex ? new SyncQueue(conn) : null);
            return new HostImportSession(
                HostImporters.Create(store, embedder, new VectorSearch(conn), new ImportLog(conn), writer),
                () =>
                {
                    var held = DocsLock.TryAcquire(dbPath);
                    writer.HoldsLock = held is null ? null : held.IsHeldIn;
                    return held;
                },
                Close);
        }
        catch
        {
            try { Close(); } catch { /* the first failure is the one to report */ }
            throw;
        }
    }

    /// <summary>
    /// Takes the docs lock, which the session keeps until it is disposed. Null when another importer has it; a database
    /// that stays busy counts as that, as it does for the background import.
    /// </summary>
    private DocsLock? TryLockKnowledge()
    {
        if (_lock is not null || acquireDocsLock is null) return _lock;
        try
        {
            return _lock = acquireDocsLock();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY, SQLITE_LOCKED
        {
            ExceptionLogger.LogChain("[total-recall] the database is busy; knowledge is not imported", ex);
            return null;
        }
    }

    /// <summary>
    /// <paramref name="importer"/>'s knowledge, under the lock; null when it was left out. A collection that someone
    /// removed meanwhile ends that importer's import, which is not a failure, and what it stored went with it.
    /// </summary>
    public ImportResult? ImportKnowledge(IImporter importer)
    {
        ArgumentNullException.ThrowIfNull(importer);
        if (KnowledgeSkipped) return null;
        if (acquireDocsLock is not null && TryLockKnowledge() is null)
        {
            KnowledgeSkipped = true;
            return null;
        }

        try
        {
            return importer.ImportKnowledge();
        }
        catch (ImportStoppedException ex) when (ex.Reason == ImportStopReason.LockLost)
        {
            KnowledgeSkipped = true;
            return null;
        }
        catch (ImportStoppedException ex) when (ex.Reason == ImportStopReason.CollectionGone)
        {
            Console.Error.WriteLine($"[total-recall] the collection of {importer.Name} was removed; its import ends here");
            return ImportResult.Empty;
        }
    }

    public void Dispose()
    {
        try { _lock?.Dispose(); }
        finally { close?.Invoke(); }
    }
}
