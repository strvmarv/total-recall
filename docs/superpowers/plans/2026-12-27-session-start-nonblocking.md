# session_start answers quickly and loads the rest in the background: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `session_start` answers within seconds on any run; importing, the usage scan and the self-test run in one background loader whose progress and failures are reported.

**Architecture:** One `BackgroundLoader` per server process, started by session initialization, with its own connection, embedder and importers. Importers write through an `IImportWriter`; on SQLite each file is one write-lock transaction that also checks the docs lock. A `_meta` row (`DocsLock`) lets one server at a time import knowledge.

**Tech Stack:** .NET 10 NativeAOT, C# shell over F# core, Microsoft.Data.Sqlite with sqlite-vec, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-27-session-start-nonblocking-design.md` (approved, read-only)

## Global Constraints

- `session_start` waits for the loader's memories and usage steps, or **3 seconds** from the loader's start; a later call never waits.
- The loader's local embedder uses **2** threads. Lock: renewed while held, taken over after **10 minutes** without renewal or when its process is dead on this machine, retried every **30 seconds**.
- Nothing starts the loader at boot: `initialize`, `tools/list` and `dump-catalog` stay as they are.
- A cancelled import is not an error and is not counted as one.
- No field of the `session_start` answer is removed. Nothing but MCP JSON goes to stdout; texts go to stderr.
- AOT: no F# format strings; no `ToString()` of a Core union; new JSON types are registered in a source-generated context.
- No new schema migration; existing ones are frozen. New state is `_meta` rows.
- `postgres` mode has no docs lock and no atomic file write.
- Tests use fake importers, embedders, clocks and delays, and never wait for real time. Tests that start `git` are untouched.
- Commit messages: conventional, no trailers of any kind.

## Review Focus

1. A remote embedder that times out throws `TaskCanceledException`: one file's error, not a cancelled import. (Task 1)
2. Entries stored through a store transaction must get the configured default scope, which `SqliteStoreTransaction.Insert` does not apply by itself. (Task 2)
3. A person with nothing to import: no `loading`, no hint, no model loaded, no lock row left behind. (Tasks 8 and 10)
4. The client cancels `session_start` during the wait: the next call succeeds and only one loader ran. (Task 9)
5. The database is locked by another program while a file is stored: that file is counted as failed, nothing of it is stored, the others go on. (Task 2)

## File Structure

| File | Responsibility |
|---|---|
| `Infrastructure/Importers/ImportStoppedException.cs` | the one exception importers do not swallow |
| `Infrastructure/Embedding/CancellableEmbedder.cs` | notices a cancel between two embeddings |
| `Infrastructure/Importers/IImportWriter.cs`, `PlainImportWriter.cs`, `SqliteImportWriter.cs` | storing one imported unit |
| `Infrastructure/Storage/LeaseValue.cs` | format, parse and staleness of a lease value (shared with the transcript archive) |
| `Infrastructure/Ingestion/DocsLock.cs` | the docs lock |
| `Infrastructure/Ingestion/CollectionRemoval.cs` | the final removal transaction |
| `Infrastructure/Usage/UsageScanGate.cs` | the timer and the loader never scan at once |
| `Server/SmokeTestFailureStore.cs` | a failing self-test, kept until reported |
| `Server/BackgroundLoader.cs`, `LoaderWork.cs`, `LoadingReport.cs` | the loader, what it runs, how it is reported |

Paths in the tasks are under `src/TotalRecall.<Project>/`; tests under `tests/TotalRecall.<Project>.Tests/`. Test command:
`dotnet test tests/TotalRecall.<Project>.Tests --filter "Category!=Integration&FullyQualifiedName~<Class>"`.

---

### Task 1: Cancelling an import

**Files:**
- Create: `Infrastructure/Importers/ImportStoppedException.cs`, `Infrastructure/Embedding/CancellableEmbedder.cs`
- Modify: every `catch` around an import or ingest step in `Infrastructure/Importers/*.cs` (`ImportUtils`, `ClaudeCode`, `Cursor`, `Cline`, `Hermes`, `ProjectDocs`) and `Infrastructure/Ingestion/FileIngester.cs` (the ingest check and `IngestDirectory`)
- Test: `Infrastructure.Tests/Importers/ImportCancellationTests.cs`

**Interfaces:**
- Produces:
  - `public enum ImportStopReason { Cancelled, LockLost, CollectionGone }`
  - `public sealed class ImportStoppedException(ImportStopReason reason) : Exception` with `Reason`
  - `public sealed class CancellableEmbedder(IEmbedder inner, CancellationToken ct) : IEmbedder, IDisposable`: `Embed` and `EmbedQuery` throw `ImportStoppedException(Cancelled)` when `ct` is cancelled, checked before the call; `Descriptor` passes through; `Dispose` disposes the inner embedder when it is disposable.

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory] // claude-code memory, claude-code reference, copilot plan, cursor global + rule file, cline rule + task, opencode, hermes piece, project docs
[MemberData(nameof(Hosts))]
public void ACancelledEmbed_LeavesTheImporter(ImporterCase c) =>
    Assert.Equal(ImportStopReason.Cancelled,
        Assert.Throws<ImportStoppedException>(() => c.Run(new CancellableEmbedder(new FakeEmbedder(), Cancelled))).Reason);

[Fact] public void AnEmbedderTimeout_IsOneFilesError()
{   // ScriptedEmbedder throws TaskCanceledException for the first of two files
    var r = ImportTwoFiles(new CancellableEmbedder(timesOutOnFirst, CancellationToken.None));
    Assert.Equal((1, 1), (r.Imported, r.Errors.Count));
}

[Fact] public void ACancelDuringTheIngestCheck_IsNotSwallowed() // rows are stored, then Validate's embed is cancelled
{   Assert.Throws<ImportStoppedException>(() => ingester.IngestFile(file, collectionId));
    Assert.Equal(expectedRows, RowsOf(collectionId)); }
```

- [ ] **Step 2: Run them; expect** compile errors, then failures for every importer (the exception is recorded as an error).
- [ ] **Step 3: Implement.** The filter is `catch (Exception ex) when (ex is not ImportStoppedException)`. Catches that only guard directory listing or JSON parsing stay.
- [ ] **Step 4: Run the class and `FullyQualifiedName~Import`; expect PASS.**
- [ ] **Step 5: Commit** `feat: let an import be cancelled between two embeddings`

### Task 2: The import writers

**Files:**
- Create: `Infrastructure/Importers/IImportWriter.cs` (with the records), `PlainImportWriter.cs`, `SqliteImportWriter.cs`
- Modify: `Infrastructure/Storage/SqliteStoreTransaction.cs`, `Infrastructure/Storage/SqliteStore.cs` (`WithScope` becomes `internal`), `Infrastructure/Sync/SyncQueue.cs`
- Test: `Infrastructure.Tests/Importers/SqliteImportWriterTests.cs`, `PlainImportWriterTests.cs`

**Interfaces:**
- Produces:

```csharp
/// CompleteExisting: the id is derived from the content, so an entry that already has it (in any tier) is completed, not duplicated.
public sealed record ImportRow(Tier Tier, ContentType Type, InsertEntryOpts Opts, ReadOnlyMemory<float> Embedding, bool CompleteExisting = false);
public sealed record ImportLogRow(string SourceTool, string SourcePath, string ContentHash, string TargetEntryId, Tier Tier, ContentType Type);
/// RequiredCollectionId: a cold knowledge row that must still exist when the batch is stored.
public sealed record ImportBatch(IReadOnlyList<ImportRow> Rows, ImportLogRow? Log = null, string? RequiredCollectionId = null);
public enum ImportWriteResult { Stored, AlreadyImported }
public interface IImportWriter { ImportWriteResult Write(ImportBatch batch); } // throws ImportStoppedException(LockLost | CollectionGone)

public sealed class PlainImportWriter(IStore store, IVectorSearch vectors, IImportLog? importLog = null) : IImportWriter;
public sealed class SqliteImportWriter(SqliteStore store, SyncQueue? queue = null) : IImportWriter
{
    /// Set while the knowledge step runs: false means the docs lock is no longer ours.
    public Func<SqliteStoreTransaction, bool>? HoldsLock { get; set; }
    internal Action<string>? BeforeStep { get; set; }
}
// SqliteStoreTransaction
internal bool IsImported(string contentHash);
internal void EnqueueSync(string entityType, string operation, string? entityId, string payload); // Step("enqueue")
// SyncQueue
internal static void EnqueueRow(MsSqliteConnection conn, SqliteTransaction? tx, string entityType, string operation, string? entityId, string payload);
```

`SqliteImportWriter.Write`, in one `BeginImmediateTransaction`, in this order:
1. `HoldsLock` set and false: throw `LockLost`.
2. `Log` set and its hash in `import_log`: return `AlreadyImported`.
3. `RequiredCollectionId` set and no such row: throw `CollectionGone`.
4. Each row: every row must carry an id. With `CompleteExisting` and the id present in the row's tier, else Hot, Warm, Cold, of the same content type: insert no row; add the vector only when the entry has none and its content equals `Opts.Content`; the log row then names the tier it is in. Otherwise insert the row and its vector with the store's default scope (`store.WithScope`).
5. With a queue, for each inserted row: `EnqueueSync("memory", "upsert", id, SyncPayload.Upsert(entry, type, tier))`, the entry read back in the transaction.
6. The log row, then commit.

`PlainImportWriter` does what the importers do today, statement by statement: insert, vector, then the log; `CompleteExisting` keeps today's `InsertOrRepairMemory` lookup and its recovery when two importers race. It checks neither the lock nor the collection. A batch with `Log` on a writer without an import log throws `InvalidOperationException`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory] // the fault is thrown before the named step
[InlineData("insert-row")] [InlineData("insert-vec")] [InlineData("enqueue")] [InlineData("log-import")]
public void AFaultBeforeAnyWrite_StoresNothing_AndTheNextRunStoresItOnce(string step)
{
    writer.BeforeStep = s => { if (s == step) throw new IOException("killed"); };
    Assert.Throws<IOException>(() => writer.Write(ThreeRowBatch()));
    Assert.Equal((0, 0, 0, 0), Counts()); // rows, vectors, queue rows, import_log rows
    writer.BeforeStep = null;
    Assert.Equal(ImportWriteResult.Stored, writer.Write(ThreeRowBatch()));
    Assert.Equal((3, 3, 3, 1), Counts());
}
[Fact] public void AlreadyLogged_StoresNothing();        // returns AlreadyImported, Counts() unchanged
[Fact] public void LockLost_StoresNothing();             // HoldsLock = _ => false; Reason LockLost; Counts() all 0
[Fact] public void MissingCollection_StoresNothing();    // Reason CollectionGone; Counts() all 0
[Fact] public void DefaultScope_IsApplied();             // new SqliteStore(conn, "team-x"): stored Scope == "team-x"
[Fact] public void CompleteExisting_AddsTheMissingVectorAndLogsTheTierItIsIn(); // the entry sits in Hot: 1 row, 1 vector, log tier "hot"
[Fact] public void CompleteExisting_LeavesAnEditedEntryWithoutAVector();        // content differs: 0 vectors, 1 log row
[Fact] public void ALockedDatabase_FailsTheWriteAndStoresNothing(); // a second connection holds BEGIN IMMEDIATE, busyTimeoutMs: 1; SqliteException; after release Counts() all 0
[Fact] public void Plain_WritesThroughTheStoreAndQueuesInCortex();  // over RoutingStore: 1 row, 1 vector, 1 queue row, 1 log row
```

- [ ] **Step 2: Run both classes; expect** compile errors.
- [ ] **Step 3: Implement the types above.** `SyncQueue.Enqueue` calls `EnqueueRow` with no transaction.
- [ ] **Step 4: Run both classes and `FullyQualifiedName~SyncQueue`; expect PASS.**
- [ ] **Step 5: Commit** `feat: store an imported file in one transaction`

### Task 3: Host importers store through the writer

**Files:**
- Modify: `Infrastructure/Importers/ImportUtils.cs`, `ClaudeCodeImporter.cs`, `CopilotCliImporter.cs`, `CursorImporter.cs`, `ClineImporter.cs`, `OpenCodeImporter.cs`, `HermesImporter.cs`
- Modify: `Infrastructure/Importers/ImportIds.cs` (its comment says only memories use derived ids)
- Test: `Infrastructure.Tests/ImportRepairTests.cs`, `ImportUtilsTests.cs`, `Ingestion/ImporterFailureTests.cs`, new `Importers/ReferenceImportTests.cs`

**Interfaces:**
- Consumes: Task 2's types.
- Produces: each importer's constructor gains a last parameter `IImportWriter? writer = null`; null means `new PlainImportWriter(store, vectorSearch, importLog)`. `ImportUtils.ImportMarkdownFile` takes `IImportWriter writer` in place of `IVectorSearch`. `ImportUtils.ImportEntry(IStore store, IEmbedder embedder, IImportWriter writer, string sourceToolName, string sourcePath, string contentHash, Tier tier, ContentType type, InsertEntryOpts opts) : ImportWriteResult` replaces `InsertOrRepairMemory` and is also what Cursor's global rules, Cline's task summaries and Hermes's pieces call.

`ImportEntry` gives **every** entry, knowledge included, the id `ImportIds.FromHash(contentHash)` and `CompleteExisting: true`; it looks the entry up first and embeds the stored content when there is one, else `opts.Content`; it embeds before anything is written, and passes the writer `opts with { Content = <the text it embedded> }`, so the vector of an entry edited since is kept. An `AlreadyImported` answer is tallied as skipped.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void TwoServersImportingOneReferenceFile_StoreOneEntry()
{   // two importers, each with its own connection and SqliteImportWriter on one file database;
    // the first one's embedder runs the second importer to its end before it returns
    Assert.Equal(1, ColdKnowledgeRows()); Assert.Equal(1, ImportLogRows());
}
[Fact] public void AReferenceFileCutOffAfterItsRow_IsCompletedNotRepeated(); // plain writer, vector insert throws once; second run: 1 row, 1 vector, 1 log row
[Fact] public void AFailedEmbed_LeavesNoRow_ForAMemoryToo();                 // was: the row stayed until the retry
```

Existing tests to change in `ImportRepairTests.cs`: those that expect a memory's row to exist after a failed embed (it now does not, and the retry stores it once), and those that pin random ids for knowledge (`ImportMarkdownFile_Knowledge_KeepsRandomId`, `ClaudeCode_MemoryFile_DerivedId_ReferenceFile_RandomId`, `OtherKnowledgeImporters_KeepRandomIds_*`), which are renamed and expect `ImportIds.FromHash`. Tests that read `EntryId`, `Tier` or `Repaired` from `MemoryImportResult` assert the id and tier from the database instead. The `Race_*` tests are re-scripted so the entry appears only once the insert has thrown. `Repair_EmbedsTheStoredContent_NotTheImportedText` runs over both writers.

- [ ] **Step 2: Run `FullyQualifiedName~Import`; expect** the new tests to fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run `FullyQualifiedName~Import|FullyQualifiedName~Hermes|FullyQualifiedName~Cline|FullyQualifiedName~Cursor|FullyQualifiedName~OpenCode`; expect PASS.**
- [ ] **Step 5: Commit** `feat: import host files through the import writer`

### Task 4: Project docs store through the writer

**Files:**
- Modify: `Infrastructure/Ingestion/HierarchicalIndex.cs`, `FileIngester.cs`, `Infrastructure/Importers/ProjectDocsImporter.cs`
- Modify, so project docs keep importing after this commit: the five places that build the index of a `ProjectDocsImporter` pass it `new PlainImportWriter(store, vec, importLog)`: `Server/ServerComposition.cs` (sqlite, postgres, cortex with the routing store), `Server/Handlers/ImportHostHandler.cs`, `Cli/Commands/ImportHostCommand.cs`
- Modify the fixtures: `Cli.Tests/TestSupport/FakeFileIngester.cs`, `Server.Tests/TestSupport/RecordingFakeFileIngester.cs`, `Infrastructure.Tests/Ingestion/IngestFailureTestBase.cs`, `Infrastructure.Tests/Storage/PostgresLookupTests.cs`
- Test: `Infrastructure.Tests/ProjectDocsImporterTests.cs`, `HierarchicalIndexTests.cs`, new `Ingestion/ProjectDocsAtomicTests.cs`

**Interfaces:**
- Consumes: Tasks 1 and 2.
- Produces:
  - `HierarchicalIndex(IStore, IEmbedder, IVectorSearch, IImportWriter? writer = null)`; null means `new PlainImportWriter(store, vectorSearch)`. `CreateCollection` and `AddDocumentToCollection` write one batch each.
  - `HierarchicalIndex.ImportDocument(AddDocumentOpts opts, PreparedDocument prepared, ImportLogRow log) : string?` (null: already imported). Its batch has `RequiredCollectionId = opts.CollectionId`.
  - `IFileIngester.ImportFile(string filePath, string collectionId, ImportLogRow log) : IngestFileResult?` (null: already imported; the ingest check runs after the store).
  - `public interface IReportsProgress { Action<int, int>? Progress { set; } }` (files looked at, files found), implemented by `ProjectDocsImporter`, called once before the first file and after each one.

`ProjectDocsImporter` no longer calls `LogImport`. An `ImportStoppedException` leaves it, whatever the reason.

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory] [InlineData("insert-row", 1)] [InlineData("insert-row", 2)] [InlineData("insert-vec", 2)] [InlineData("enqueue", 2)] [InlineData("log-import", 1)]
public void AFaultInsideAFile_StoresNothingOfIt_AndTheNextRunStoresItOnce(string step, int nth);
[Fact] public void ACancelInTheMiddleOfAFile_StoresNothingOfIt();  // three chunks, cancelled in the second embed: only the collection row
[Fact] public void ACancelInTheIngestCheck_KeepsTheFile_AndItIsNotImportedAgain(); // next run: Imported 0, Skipped 1
[Fact] public void TheCollectionRemovedBetweenTwoFiles_StopsAndIsNotRecreated();   // Reason CollectionGone, no collection, no rows
[Fact] public void AFaultWhileTheCollectionIsCreated_LeavesNoRowWithoutAVector();
[Fact] public void Progress_CountsFilesLookedAt();  // 3 files, one already imported, one empty: (0,3) (1,3) (2,3) (3,3)
```

- [ ] **Step 2: Run them; expect** compile errors, then failures.
- [ ] **Step 3: Implement.** Document and chunk ids are assigned in `HierarchicalIndex` before the write.
- [ ] **Step 4: Run `FullyQualifiedName~Ingest|FullyQualifiedName~ProjectDocs|FullyQualifiedName~HierarchicalIndex`, then `Server.Tests` and `Cli.Tests`; expect PASS.** Add one composition test: over a temporary repository with one doc, `session_start` still stores it and its `import_log` row. It joins the `process-environment-console` collection and points the working directory, `HOME`, `USERPROFILE` and the other host variables at temporary folders, restoring them, as `TranscriptReadAcceptanceTests` does; so does every later test that runs the real importers.
- [ ] **Step 5: Commit** `feat: store a project docs file in one transaction`

### Task 5: The docs lock

**Files:**
- Create: `Infrastructure/Storage/LeaseValue.cs`, `Infrastructure/Ingestion/DocsLock.cs`
- Modify: `Infrastructure/Transcripts/TranscriptStore.Embed.cs` (uses `LeaseValue`; no behaviour change)
- Test: `Infrastructure.Tests/Ingestion/DocsLockTests.cs`; the existing transcript lease tests

**Interfaces:**
- Produces:

```csharp
internal readonly record struct LeaseValue(string Machine, int Pid, string Token, long AtMs)
{
    public string Format();                                   // "<machine>:<pid>:<token>:<unix ms>"
    public static bool TryParse(string value, out LeaseValue lease); // from the right, as today
    public bool IsStale(DateTimeOffset now);                  // older than 10 min, or more than 60 s ahead
}
public sealed record DocsLockOptions(string? Machine = null, int? Pid = null, Func<string, int, bool>? IsAlive = null, TimeProvider? Time = null);
public sealed class DocsLock : IDisposable
{
    public const string MetaKey = "docs_import_lock";
    public static readonly TimeSpan RenewEvery = TimeSpan.FromMinutes(1);
    public static DocsLock? TryAcquire(string dbPath, DocsLockOptions? options = null); // null: held by another
    public bool IsHeldIn(SqliteStoreTransaction tx);          // the row carries this lock's token
    internal bool Renew();                                    // false: lost; never throws
    public void Dispose();                                    // stops renewing, removes the row if it is ours
}
```

`TryAcquire` opens its own connection and reads, decides and writes in one immediate transaction. It takes the row when it is absent, unparsable, stale, or its process is dead on this machine (`TranscriptEmbedWorker.ProcessIsAlive`). A live holder in the **same** process holds it like any other. Renewal is a `TimeProvider` timer on the lock's own connection, serialized with `Dispose` by a lock object; a failed renewal is logged and tried again at the next tick.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void SecondHolder_IsRefused_AlsoInTheSameProcess();
[Fact] public async Task TwoAtOnce_OneWins();                 // 20 rounds, two tasks behind a Barrier
[Fact] public void ADeadHolderOnThisMachine_IsReplaced();     // IsAlive = false
[Fact] public void ADeadPidOnAnotherMachine_IsNotReplaced();
[Fact] public void RenewedForAnHour_IsKept_ThenStaleAfterTenMinutes(); // fake clock; the renewals stopped by the test
[Fact] public void AfterATakeover_IsHeldInIsFalse_RenewIsFalse_AndDisposeLeavesTheNewRow();
[Fact] public void AnUnreadableRow_IsReplaced();
[Fact] public void ARowFromTheFuture_IsReplaced();
[Fact] public void Dispose_RemovesTheRow();
```

- [ ] **Step 2: Run them; expect** compile errors.
- [ ] **Step 3: Implement; move the parse, format and stale rules out of `TranscriptStore.Embed.cs` unchanged.**
- [ ] **Step 4: Run `FullyQualifiedName~DocsLock|FullyQualifiedName~Lease|FullyQualifiedName~TranscriptStore`; expect PASS.**
- [ ] **Step 5: Commit** `feat: let one server at a time import knowledge`

### Task 6: Removing a collection while docs are imported

**Files:**
- Create: `Infrastructure/Ingestion/CollectionRemoval.cs`
- Modify: `Infrastructure/Ingestion/CollectionRefresher.cs`, `Infrastructure/Sync/RoutingStore.cs`, `Server/Handlers/KbRemoveHandler.cs`, `Cli/Commands/Kb/RemoveCommand.cs`
- Test: `Infrastructure.Tests/Ingestion/CollectionRemovalTests.cs`; existing `KbRemove*` and `KbRefresh*` tests

**Interfaces:**
- Produces: `public static class CollectionRemoval { public static bool IsMember(Entry e, string collectionId); public static int Finish(IStore store, IVectorSearch vectors, string id, bool withMembers); }` returning how many members it deleted; `internal bool RoutingStore.TryGetLocal(out SqliteStore local, out SyncQueue queue)`.

`Finish` is the last step of each of the four commands; the member loops before it stay as they are, so the write lock is held briefly. For a `SqliteStore`, or a `RoutingStore` over one, it opens one immediate transaction, lists the members again **inside it** (SQL on `parent_id` and `collection_id`), deletes them when `withMembers`, deletes the row, and for a `RoutingStore` writes one `memory`/`delete` queue row per deleted id. For any other store it does today's row-by-row delete. `RefreshCommand` is reached through `CollectionRefresher`. The CLI passes `withMembers: cascade`. `IsMember` replaces the three private copies of that rule, excluding the row itself in all of them.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void AFileStoredAfterTheMembersWereListed_IsRemovedToo(); // the store decorator writes a file batch when List returns; no row keeps the collection id
[Fact] public void AFileStoredAfterTheRemoval_IsRefused();              // SqliteImportWriter: Reason CollectionGone
[Fact] public void InCortexMode_EachDeletedRowIsQueued_InTheSameTransaction(); // a fault before "enqueue" leaves rows and queue untouched
[Fact] public void WithoutMembers_OnlyTheRowGoes();
[Fact] public void AStoreThatIsNeither_IsDeletedRowByRow();             // InMemoryTestStore
```

- [ ] **Step 2: Run; expect** compile errors. **Step 3: Implement.**
- [ ] **Step 4: Run the class, `Server.Tests` `~KbRe` and `Cli.Tests` `~Kb`; expect PASS** (reported counts unchanged).
- [ ] **Step 5: Commit** `fix: remove a collection and what was stored meanwhile in one transaction`

### Task 7: Flushes report what they did and never overlap

**Files:**
- Modify: `Infrastructure/Sync/SyncService.cs`, `Server/Handlers/SessionStartHandler.cs`, `Server/ServerComposition.cs` (its construction only)
- Test: `Infrastructure.Tests/Sync/SyncServiceFlushTests.cs` (new), `Server.Tests/SessionStartHandlerTests.cs`, `SessionEndHandlerTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record FlushResult(int Sent, bool Unreachable, bool Skipped)`
  - `SyncService(..., ISkillCache? skillCache = null, SemaphoreSlim? flushGate = null)`; null means a gate of its own.
  - `Task<FlushResult> FlushAsync(CancellationToken ct)`: a flush under way elsewhere gives `Skipped` at once.
  - `Task FlushAllAsync(CancellationToken ct)`: waits for the gate and flushes again until one was `Unreachable` or sent nothing.
  - `SessionStartHandler` loses its `syncService` parameter and never flushes.

`Sent` counts every row the remote accepted: memory upserts and deletes, telemetry and skill usage. `Unreachable` is set by any `CortexUnreachableException`; the order and quotas of a flush do not change. The gate is released on every path, a cancel included.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task FlushAll_SendsAQueueLongerThanOneBatch();   // 60 memory rows: 3 upsert batches, queue empty
[Fact] public async Task FlushAll_EndsWhenARowCannotBeSent();        // one unparsable row among 30: 29 sent, returns, row still queued
[Fact] public async Task FlushAll_EndsWhenCortexIsUnreachable();     // one attempt, Unreachable
[Fact] public async Task ASecondFlushOnTheSharedGate_IsSkipped();    // two services, one gate, the first held in the remote: Skipped, remote called once
[Fact] public async Task ACancelledFlush_ReleasesTheGate();
[Fact] public async Task SessionStart_NeverFlushes();                // a remote that never answers: ExecuteAsync completes
[Fact] public async Task SessionEnd_DoesNotWaitForAFlushUnderWay();
```

- [ ] **Step 2: Run; expect** compile errors. **Step 3: Implement.**
- [ ] **Step 4: Run `Infrastructure.Tests` `~Sync&FullyQualifiedName!~GitSync` and `Server.Tests` `~Session`; expect PASS.**
- [ ] **Step 5: Commit** `feat: report what a sync flush sent and never run two at once`

### Task 8: The loader

**Files:**
- Create: `Server/BackgroundLoader.cs`, `Server/LoaderWork.cs`, `Server/SmokeTestFailureStore.cs`, `Infrastructure/Usage/UsageScanGate.cs`
- Modify: `Server/SmokeTestGate.cs`, `Server/JsonContext.cs`, `Server/ServerComposition.cs` (`BuildSmokeTest` returns `() => gate.RunIfNeeded()`, because a method group with an optional parameter does not convert to `Func<SmokeTestResult?>`)
- Test: `Server.Tests/BackgroundLoaderTests.cs`, `SmokeTestGateTests.cs`, `SmokeTestFailureStoreTests.cs`

**Interfaces:**
- Consumes: `ImportStoppedException`, `IReportsProgress`, `SqliteImportWriter.HoldsLock`, `DocsLock`, `SyncService.FlushAllAsync`.
- Produces:

```csharp
public enum LoadState { NotStarted, Running, Waiting, Completed, Failed, Cancelled }
public enum LoadStep { Memories, Usage, Knowledge, SelfTest }
public sealed record LoadSnapshot(LoadState State, LoadStep Step, int? Done, int? Total, int Errors);
public sealed record ImportedByHost(string Name, int Memories, int Knowledge, int? KnowledgeChunks);

public interface IBackgroundLoader
{
    void Start();                                   // once; later calls do nothing; never throws
    Task WaitForFirstStepsAsync(CancellationToken ct);
    LoadSnapshot Snapshot();
    IReadOnlyList<ImportedByHost> Imported();       // hosts whose memories step finished, in importer order
}

/// What one run needs; built on the loader's own thread, disposed when the loader ends.
public sealed class LoaderWork : IDisposable
{
    public required IReadOnlyList<IImporter> Importers { get; init; }
    public Func<CancellationToken, Task>? ScanUsage { get; init; }
    public Func<DocsLock?>? AcquireDocsLock { get; init; }        // null: no lock in this mode
    public Action<DocsLock?>? UseDocsLock { get; init; }          // sets or clears the writer's HoldsLock
    public Action<CancellationToken>? RunSelfTest { get; init; }
    public Func<CancellationToken, Task>? Flush { get; init; }
    public Action? OnDispose { get; init; }
}
public sealed record BackgroundLoaderOptions(Func<TimeSpan, CancellationToken, Task>? Delay = null, TextWriter? Errors = null);
public sealed class BackgroundLoader(Func<CancellationToken, LoaderWork> open, BackgroundLoaderOptions? options = null) : IBackgroundLoader, IDisposable
{
    public static readonly TimeSpan FirstStepsWait = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(30);
    public Task Completion { get; }                 // completed before Start; never faults
    public void Dispose();                          // cancels, does not wait
}

public sealed class SmokeTestFailureStore(IMetaStore meta, string version, string key = "smoke_test_failure")
{ public void Keep(SmokeTestResult failure); public void Clear(); public SmokeTestResult? Take(); }
// SmokeTestGate: last constructor parameter `SmokeTestFailureStore? failures = null`;
//   public SmokeTestResult? RunIfNeeded(CancellationToken ct = default)

public sealed class UsageScanGate
{ public Task RunAsync(Func<CancellationToken, Task> scan, CancellationToken ct);      // waits its turn
  public Task RunIfFreeAsync(Func<CancellationToken, Task> scan, CancellationToken ct); } // does nothing when one runs
```

Rules the tests pin:
- The 3 s delay starts in `Start`, so `WaitForFirstStepsAsync` shares one deadline and never waits a second time; `ct` ends only the caller's wait.
- `Detect()` runs once per importer. A thrown `Detect`, importer or step is logged, counts one error and stops only itself; an importer's `Errors` count one each and are logged.
- Knowledge: no detected importer means the lock is not taken. A null lock sets `Waiting`, waits `LockRetry`, tries again. `LockLost` drops the lock, forgets this step's error count and goes back to waiting; the importers then run again from the first. `CollectionGone` ends the project docs, is logged and is no error. The lock is released before the self-test.
- The state becomes `Completed`, or `Failed` when `Errors > 0`, **before** the flush; a failed flush is logged only. A cancel gives `Cancelled` with no error counted.
- `SmokeTestGate`: a failing result is kept before the version is recorded; a pass clears a kept one; when `ct` is cancelled it returns null, keeps nothing and records nothing, whatever was thrown (the loader's embedder throws `ImportStoppedException`, not `OperationCanceledException`). `Take` deletes the row, and returns null for another version or an unreadable value. The row is JSON through `JsonContext`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task StepsRunInOrder();                       // memories a, memories b, usage, knowledge a, knowledge b, selftest, flush
[Fact] public async Task AnImporterThatNeverReturns_EndsTheWaitAtThreeSeconds(); // the fake delay is asked for exactly 3 s, once
[Fact] public async Task FirstStepsDone_EndsTheWaitBeforeTheDelay();
[Fact] public async Task ASecondWait_AfterTheDeadline_ReturnsAtOnce();
[Fact] public async Task AFailingStep_IsCounted_AndTheNextRuns(); // state Failed, Errors 1, self-test ran
[Fact] public async Task ACancelMidImport_IsNoError();            // state Cancelled, Errors 0, Completion done, work disposed once
[Fact] public async Task AHeldLock_Waits_ThenImportsWhatIsMissing(); // Waiting while held; delay asked for 30 s; then Completed
[Fact] public async Task ALostLock_GoesBackToWaiting_AndCountsNoError();
[Fact] public async Task ACollectionThatIsGone_IsNoFailure();
[Fact] public async Task NothingDetected_TakesNoLock_AndCompletes();
[Fact] public async Task OpenThrows_IsReportedAsFailed_AndTheWaitEnds();
[Fact] public async Task DisposeBeforeStart_ThenStart_RunsNothing();
[Fact] public async Task ProgressIsKnownOnlyInTheKnowledgeStep(); // Done and Total null before and after
[Fact] public void AFailingSelfTest_IsTakenOnce_AndNotByAnotherVersion();
[Fact] public void AKillBetweenTheResultAndTheVersion_KeepsTheResult(); // SetMeta of the version throws: the failure is there
[Fact] public void ACancelInsideAnEmbed_IsNoSelfTestResult();  // run throws ImportStoppedException(Cancelled): null, nothing kept, no version recorded
[Fact] public async Task TheTimersScan_IsSkippedWhileAnotherRuns();
```

- [ ] **Step 2: Run; expect** compile errors. **Step 3: Implement.** The run is one `Task.Run`; shared state sits behind one lock object.
- [ ] **Step 4: Run the three classes; expect PASS.** `SessionLifecycle` still calls the gate the old way at this point.
- [ ] **Step 5: Commit** `feat: add the background loader`

### Task 9: session_start and status use the loader

**Files:**
- Create: `Server/LoadingReport.cs`, `Server.Tests/TestSupport/TestLoader.cs`
- Modify: `Server/SessionLifecycle.cs`, `Server/JsonContext.cs`, `Server/Handlers/SessionStartHandler.cs`, `StatusHandler.cs`, `Server/ServerComposition.cs`
- Test: `Server.Tests/SessionLifecycleLoadingTests.cs`, `ServerCompositionLoaderTests.cs`; existing `SessionLifecycle*Tests`, `ServerComposition*Tests`, `BackgroundShutdownTests`, `Infrastructure.Tests/Storage/PostgresLookupTests.cs`

**Interfaces:**
- Consumes: Task 8.
- Produces:
  - `LoadingStatusDto(string State, string Step, int? Done, int? Total, int Errors)` (`state`, `step`, `done`, `total`, `errors`); `BackgroundTasksDto(..., LoadingStatusDto? Loading = null)` as `loading`, left out when null.
  - `LoadingReport.ForSessionStart(LoadSnapshot)` (`running`, `waiting`, `failed`, else null), `ForStatus(LoadSnapshot)` (also `completed`), `HintFor(LoadSnapshot) : Hint?`. Steps are `memories`, `usage`, `knowledge`, `selfTest`.
  - `SessionLifecycle(IBackgroundLoader? loader, IStore store, ...)`: replaces `importers`; the parameters `usageIndexer` and `smokeTest` go.
  - `SessionStartHandler(..., Func<SmokeTestResult?>? takeSmokeTestFailure = null)`; `StatusHandler(..., Func<LoadSnapshot>? loading = null)`.
  - `ServerCompositionHandles.Loader` (internal `BackgroundLoader?`); `TestLoader.Over(params IImporter[] importers)`, a real loader over fakes that a test awaits.

`EnsureInitializedAsync` calls `Start`, awaits `WaitForFirstStepsAsync(ct)`, then `RunInit`. `RunInit` builds `importSummary` and `projectDocs` from `Imported()`. The cached result holds no `loading`; both returns of `EnsureInitializedAsync` lay the live value and the hint over it, as `WithCurrentStorage` does for the storage name. The hint is first in the list, `Priority` 1, `Type` `loading_in_progress`, and reads: `Still loading <what> in the background[ (<done>/<total> files)]. Searches may miss it until it is done; the server is usable meanwhile.`, where `<what>` is `memories from other tools`, `token usage`, `project docs and other knowledge` or `the self-test`; while waiting: `Project docs and other knowledge are waiting: another total-recall server is importing. Searches may miss them until then; the server is usable meanwhile.` `SessionStartHandler` sets `SmokeTest` from `takeSmokeTestFailure`; a throw there is logged and ignored.

Composition, for each mode, one private `Open...LoaderWork(ct)` method:

| | sqlite, git | cortex | postgres |
|---|---|---|---|
| connection | own `SqliteConnection.Open(resolvedDbPath)` | same | the shared data source |
| embedder | `CreateFromConfig(cfg.Embedding, ArchivePass.PassIntraOpThreads)` in a `CancellableEmbedder` | same | same |
| store, writer | `SqliteStore` with the default scope, `SqliteImportWriter(store)` | `SqliteImportWriter(store, new SyncQueue(conn))` | `PostgresStore`, `PlainImportWriter` |
| usage | the indexer, through the `UsageScanGate` | the same, with the queue | none |
| lock | `DocsLock.TryAcquire(resolvedDbPath)` | same | none |
| self-test | the gate over this store, today's skip rules | same | same, per-machine keys |
| flush | none | `FlushAllAsync` of its own `SyncService`, on the shared gate | none |

The seven importers and the two usage importers are built only here. The self-test's skip rules (a re-embed that is `Idle` or `Running`, an embedder that is not local with 384 dimensions) move with it, unchanged. `UsageRefreshScheduler`'s pass runs through `RunIfFreeAsync`. `Dispose` cancels the loader before the re-index and adds `Loader.Completion` to `WaitForStop`. `BuildRegistry` passes the loader's snapshot to `StatusHandler`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task AStuckImporter_DoesNotHoldTheAnswer();      // answer has loading {running, memories}, the hint first, importSummary empty
[Fact] public async Task AMemoryImportedInTime_IsInTheCounts_EvenIfTheUsageScanNeverEnds();
[Fact] public async Task Loading_IsLiveOnACachedAnswer();            // running, then after Completion: backgroundTasks null and no hint
[Fact] public async Task TheHint_IsExemptFromTheCapOfFive();
[Fact] public async Task ACancelledCall_DoesNotStartASecondLoader_AndTheNextAnswers();
[Fact] public async Task SessionRefreshFirst_StartsTheLoader();
[Fact] public async Task Status_ShowsCompletedAndFailed_SessionStartOnlyFailed();
[Fact] public async Task AFailedSelfTest_IsReportedOnce_OnACachedAnswerToo();
[Theory] [InlineData("sqlite")] [InlineData("cortex")]
public async Task Composition_RunsOneLoaderOnlyAfterSessionStart(string mode); // NotStarted after tools/list; status and memory_search answer while an importer is blocked
[Fact] public void Dispose_WaitsForTheLoader();                      // blocked embed: ShutdownDelay asked for; released: BackgroundWorkStillRunning false
[Fact] public async Task ACortexThatNeverAnswers_DoesNotDelaySessionStart();
```

Existing tests that expect imports to be done when `session_start` returns await `Loader.Completion` first. The lifecycle smoke-test tests move to the loader or the composition with the same assertions.

- [ ] **Step 2: Run; expect** compile errors. **Step 3: Implement.** Composition needs one seam for the blocked importer: an internal `Func<LoaderWork, LoaderWork>? LoaderWorkForTests` argument on `OpenConfigured` and `OpenCortexForTest`.
- [ ] **Step 4: Run all of `Server.Tests` and the build of the solution; expect PASS.** `dump-catalog` output equals `catalog.json`.
- [ ] **Step 5: Commit** `fix: answer session_start before slow imports finish`

### Task 10: Two servers, kills and removals over real databases

**Files:**
- Test: `Server.Tests/LoaderAcceptanceTests.cs` (file databases, the real importers, fake embedder and clock)
- Modify: only what a failing test proves wrong

**Interfaces:**
- Consumes: everything above.

- [ ] **Step 1: Write the tests**

```csharp
[Fact] public async Task TwoServersStartedTogether_OneCollection_EveryFileOnce();
[Fact] public async Task TheWaitingServer_ThenImportsItsOwnRepository();       // two repositories: two collections, all files
[Fact] public async Task ATakeoverInTheMiddleOfAFile_StoresTheFileOnce();      // the old holder is inside an embed when its lock goes stale
[Fact] public async Task ATakeoverDuringAnotherImportersKnowledge_StoresItOnce(); // copilot plan file
[Fact] public async Task RemovingTheCollectionDuringTheImport_LeavesNoOrphan_AndDoesNotRecreateIt(); // kb_remove called between two files and during a file
[Fact] public async Task ServerClosedMidFile_ThenStartedAgain_EveryFileOnce_AndNoErrorCounted();
[Fact] public async Task NothingToImport_NoLoading_NoHint_NoEmbed_NoLockRow();
[Fact] public async Task InCortexMode_EveryStoredRowHasOneQueueRow_AndTheLoaderSendsThemAll(); // 60 entries, a fake remote
```

- [ ] **Step 2: Run them.** A failure here is a defect in an earlier task: fix it there, with a unit test beside that code.
- [ ] **Step 3: Run the class 20 times in a row; expect** no failure.
- [ ] **Step 4: Commit** `test: cover two servers, kills and removals during the background import`

### Task 11: Explicit imports take the docs lock

**Files:**
- Create: `Infrastructure/Importers/HostImporters.cs`
- Modify: `Server/Handlers/ImportHostHandler.cs`, `Server/JsonContext.cs`, `Cli/Commands/ImportHostCommand.cs`, `Server/ServerComposition.cs` (uses `HostImporters`)
- Test: `Server.Tests/ImportHostHandlerTests.cs`, `Cli.Tests/Commands/ImportHostCommandTests.cs`

**Interfaces:**
- Consumes: `DocsLock`, `SqliteImportWriter`.
- Produces:
  - `public static IReadOnlyList<IImporter> HostImporters.Create(IStore, IEmbedder, IVectorSearch, IImportLog, IImportWriter)`: the seven importers, project docs last. It replaces the five copies of that list.
  - `public sealed class HostImportSession : IDisposable` with `Importers`, `static Open(string dbPath, IEmbedder embedder)` (own connection, migrations, `SqliteImportWriter`), `DocsLock? TryLockKnowledge()` (also sets the writer's `HoldsLock`). `ImportHostHandler`'s `ImporterSetProvider` seam and the CLI's injected importers stay, without a lock.
  - `ImportHostResultDto(..., string? KnowledgeSkipped = null)` as `knowledgeSkipped`, left out when null.

When the lock is held: memories are imported, `ImportKnowledge` is not called, and the answer (`knowledgeSkipped`, and a line on the CLI's stdout, or the JSON field with `--json`) says `Another total-recall server is importing knowledge into this database. Memories were imported; knowledge was skipped. Try again later.` A lock lost on the way gives the same text and keeps what was stored. `dry_run` takes no lock. Exit codes do not change. The handler now closes its connection and embedder.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task WhileTheLockIsHeld_MemoriesOnly_AndSaysSo();  // held by a DocsLock in this same process
[Fact] public async Task ALockLostOnTheWay_IsSaid_NotThrown();
[Fact] public async Task WhenFree_KnowledgeIsImported_AndTheLockIsReleased(); // no _meta row afterwards; no knowledgeSkipped key in the JSON
[Fact] public async Task DryRun_TakesNoLock();
[Fact] public void Cli_WhileTheLockIsHeld_MemoriesOnly_ExitZero();     // text and --json
```

- [ ] **Step 2: Run; expect** failures. **Step 3: Implement.**
- [ ] **Step 4: Run both classes and `~ServerComposition`; expect PASS.**
- [ ] **Step 5: Commit** `fix: keep import_host out of a running background import`

### Task 12: Documentation

**Files:**
- Modify: `AGENTS.md`, `skills/commands/SKILL.md` (above `## Commands`, whose part before that heading must stay under 10,000 characters), `skills/using-total-recall/SKILL.md`, `.kiro/steering/total-recall.md`, `docs/TODO.md`, and any page under `docs/` or `README.md` that says `session_start` imports or runs the self-test before it answers (`grep -rn "session_start" docs README.md`)
- Test: `npm run test:shim`

- [ ] **Step 1: `AGENTS.md`.** Session Lifecycle: the loader, its four steps, the 3 s wait, what is reported, the docs lock, the self-test kept for the next start, the flush moved out. Shutdown and background work: the loader is waited for. WHERE TO LOOK: rows for the loader, the import writers, the docs lock and the collection removal; correct the rows and steps this change makes wrong (import sync, project docs, smoke test, knowledge ingest).
- [ ] **Step 2: The three startup texts**, each with: `If backgroundTasks.loading shows running or waiting, say once what is still loading and that searches may miss it for now; the server is usable. If it shows failed, say that part of the import failed (errors is the count) and that the server's stderr log has the details.`
- [ ] **Step 3: `docs/TODO.md`.** The Cursor item about the 60 s limit: say what is fixed here and keep only what is not.
- [ ] **Step 4: Run `npm run test:shim`; expect PASS** (it checks the 10,000 characters and the host pages).
- [ ] **Step 5: Commit** `docs: describe the background loader`

## After the tasks

By hand, for the pull request: publish the `linux-x64` binary, set `TOTAL_RECALL_HOME` to an empty directory, start `serve` in this repository, and time `session_start` and a `status` right after it. Run `scripts/aot-sync-smoke.sh` with the same binary.
