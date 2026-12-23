# Ingest Scope and Empty Scope Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** Ingested and imported content is found by default searches, and an explicit ingest scope is stored and honoured (issue #259).

**Architecture:** One helper, `ScopeDefault`, resolves the effective default scope. `SqliteStore` uses it to fill a blank scope on writes and to read a stored `''` as the default in scoped lists; `HybridSearch` does the same in its post-filter. The ingest chain threads `scope` down to every knowledge row.

**Tech Stack:** .NET 10 NativeAOT, C#, SQLite, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-23-ingest-scope-and-empty-scope-design.md`

## Global Constraints

- The effective default is `[scope] default`; absent or blank it is `user:local`.
- No migration, no backfill, no rewriting of existing rows.
- `SqliteStoreTransaction`, the shared `SqlRows` helpers, `PostgresStore`, git sync, tool schemas and `catalog.json` do not change.
- No F# format strings or reflection (NativeAOT).
- New tests go in files **without** `[Trait("Category", "Integration")]`; the standard run is `--filter "Category!=Integration"`.
- Tests never depend on the developer's `~/.total-recall`: pass `defaultScope` explicitly or rely on the built-in `user:local`.
- Commit messages are `type(scope): subject`, with no AI attribution or co-author trailer.

## Review Focus

- A blank `[scope] default = ""`: handlers and stores both use `user:local` (Task 1 test).
- A configured non-default `team:x`: written by inserts, and `''` rows are found when it is searched (Tasks 1 and 2 tests).
- A search for `["project:x"]` only: no `''` rows (Task 2 test).
- `kb_ingest_file` into a `project:x` collection with no scope: `project:x` (Task 3 test).
- Refresh of a legacy collection stored with `''`: ends up with the default, not `''` (Task 3 test).

---

### Task 1: One effective default, filled in on every SqliteStore write

**Files:**
- Create: `src/TotalRecall.Infrastructure/Storage/ScopeDefault.cs`
- Modify: `src/TotalRecall.Infrastructure/Storage/SqliteStore.cs` (constructors, `Insert`, `InsertWithEmbedding`, `Update`)
- Modify: `src/TotalRecall.Host/Program.cs` (`Main`), `src/TotalRecall.Server/ServerComposition.cs` (`ResolveScopeDefault`)
- Modify: `tests/TotalRecall.Infrastructure.Tests/SqliteStoreIntegrationTests.cs` (`Insert_WithoutScope_DefaultsToEmptyString`)
- Test: `tests/TotalRecall.Infrastructure.Tests/ScopeDefaultTests.cs`

**Interfaces (Produces), namespace `TotalRecall.Infrastructure.Storage`:**

```csharp
public static class ScopeDefault
{
    public const string Fallback = "user:local";
    public static string Resolve(string? configured);   // blank or null -> Fallback
    public static string Current { get; }               // the process value; Fallback until a source is set; evaluated lazily, once
    public static void SetSource(Func<string?> source); // entry point only; a throwing source yields Fallback
    public static string? FromConfig(TotalRecall.Core.Config.TotalRecallConfig config);
    public static IReadOnlyList<string> Matching(IReadOnlyList<string> requested, string effectiveDefault);
    // requested plus "" when requested contains effectiveDefault (ordinal); otherwise requested unchanged
}
```

`SqliteStore(string dbPath, string? defaultScope = null)` and `SqliteStore(SqliteConnection connection, string? defaultScope = null)`. The store holds `defaultScope` resolved, or `ScopeDefault.Current` when the argument is null, and exposes it as `public string DefaultScope { get; }`. Production constructions pass no argument: `Program.Main` calls `ScopeDefault.SetSource(() => ...)` once, reading `new ConfigLoader().LoadEffectiveConfig().Scope`, before it dispatches to the server or the CLI. That one line covers every construction site (there is one executable): `ServerComposition` (the re-index worker, SQLite, Cortex), `MigrateToRemoteHandler` (source store), `ImportHostHandler`, `InsightsHandler`, CLI `MemoryComponents`, `ReindexEmbeddings`, `ImportHost`, `Compact`, `Status`, `Memory/Recent`, `Memory/Inspect`, `Memory/Export`, `Kb/List`, `Kb/Remove`, `Kb/Refresh`, `PinnedFloor`, `PanelStatusReader`, `SyncSetupService`, `GitSyncRunner`, `ReviewService`, `IsolatedBenchmark`; and `HybridSearch` in `ServerComposition` (three) and `IsolatedBenchmark`. Do not call `SetSource` in tests that run in parallel.

So that the wiring is testable, the lambda's body is `ScopeDefault.FromConfig(TotalRecallConfig config) -> string?` (unwraps `Scope`, then `Default`; null when absent), which `ResolveScopeDefault` uses too.

Writes: in the three non-transactional methods, `opts.Scope` that is null or whitespace becomes `DefaultScope` on insert; in `Update`, a non-null blank `Scope` becomes `DefaultScope`, and null stays null. `SqliteStoreTransaction` is not touched.

`ServerComposition.ResolveScopeDefault` returns `ScopeDefault.Resolve(<configured or null>)`, never null or blank.

- [ ] **Step 1: Write failing tests** in `ScopeDefaultTests.cs` (in-memory connection with `MigrationRunner.RunMigrations`, as `FileIngesterTests` does):
  - `Resolve_NullOrBlank_IsUserLocal` for `null`, `""`, `"  "`; `Resolve("team:x")` is `"team:x"`.
  - `Matching_IncludesEmptyOnlyWithDefault`: `Matching(["user:local"], "user:local")` contains `""`; `Matching(["project:x"], "user:local")` does not; `Matching(["project:x","user:local"], "user:local")` does.
  - `Insert_BlankScope_StoresDefault` for scope `null`, `""`, `" "`, through both `Insert` and `InsertWithEmbedding`: stored `Scope` is `user:local`; with `new SqliteStore(conn, "team:x")` it is `team:x`; an explicit `project:x` is kept.
  - `Update_BlankScope_StoresDefault_NullLeaves`.
  - `FromConfig_ReadsScopeDefault`: a config loaded from a temp TOML with `[scope] default = "team:x"` gives `team:x`; `LoadDefaults()` gives `user:local`.
  - `TransactionInsert_EmptyScope_StaysEmpty`: through `BeginTransaction()`, an insert with no scope reads back `""`.
- [ ] **Step 2:** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ScopeDefaultTests"`; expected: compile failure / FAIL.
- [ ] **Step 3:** Implement. Change the pinned integration test to expect `user:local` and rename it `Insert_WithoutScope_StoresDefaultScope`.
- [ ] **Step 4: Restore empty-scope seeding in existing tests.** Some tests seed local rows with no scope through `Insert` and rely on `''`: `ScanRig.AddMemory` (`tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncScannerTestSupport.cs`), `GitSyncScannerReadTests`, `LocalEntryReaderTests.TheMapping_EqualsTheScansView_ForEmptyProjectAndScope`, `NowTestSupport.Insert`, and `SeedPins`, `SeedConflicts` and the hold seed in `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs`. When the seed asks for no scope, make the helper store `''` (insert through `BeginTransaction()`, or `UPDATE <table> SET scope=''` by SQL afterwards). Change seeding only; assertions stay as they are. No git sync production code changes.
- [ ] **Step 5:** Run `TR_GITSYNC_TESTS=1 dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, then the Integration tests of `SqliteStoreIntegrationTests`. Expected: pass. A further failure of the same kind is fixed the same way; anything else is reported.
- [ ] **Step 6:** Commit `fix(scope): every local SqliteStore write stores a scope`.

### Task 2: A stored empty scope counts as the default when reading

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Storage/SqliteStore.cs` (`List`, scope clause)
- Modify: `src/TotalRecall.Infrastructure/Search/HybridSearch.cs` (constructor, scope post-filter)
- Test: `tests/TotalRecall.Infrastructure.Tests/EmptyScopeReadTests.cs`
- Test: `CliImport_NonDefaultScope` goes in a memory import command test in `tests/TotalRecall.Cli.Tests`, and `MemoryImport_FoundByDefaultScope` in a `tests/TotalRecall.Server.Tests` file; the other cases below go in `EmptyScopeReadTests.cs`. Step 2 runs all three.

**Interfaces:**
- Consumes: `ScopeDefault.Matching`, `ScopeDefault.Current`, `SqliteStore.DefaultScope`.
- Produces: `HybridSearch(IVectorSearch, IFtsSearch, IStore, string? defaultScope = null)`; null means `ScopeDefault.Current`. Production constructions pass nothing.

`SqliteStore.List` builds its `scope IN (...)` from `Matching(opts.Scopes, DefaultScope)`; `HybridSearch` builds its set from `Matching(opts.Scopes, defaultScope)`. No filter given means no filter, as today.

- [ ] **Step 1: Write failing tests.** `''` rows are seeded through `BeginTransaction()` (the only path that stores one).
  - `List_DefaultScope_ReturnsEmptyScopeRows`; `List_OtherScopeOnly_ExcludesThem`; `List_OtherPlusDefault_IncludesThem`.
  - The same three through `HybridSearch` with the real `VectorSearch`, `FtsSearch` and a `FakeEmbedder`, for knowledge and for memory.
  - One case with store and search built for `team:x`: `["team:x"]` finds the `''` row, `["user:local"]` does not.
  - `BlankConfiguredDefault_FindsEmptyRows`: store and search built with `ScopeDefault.Resolve("")`; `["user:local"]` finds the `''` row.
  - `MemoryImport_FoundByDefaultScope` (Server tests if `MemoryImportHandler` needs them): a `memory_import` envelope with one entry, then a default search returns it.
  - `CliImport_NonDefaultScope`: the CLI `memory import` command given `new SqliteStore(conn, "team:x")` stores `team:x`.
  - `ImportedMemory_FoundByDefaultScope`: run `ClaudeCodeImporter` (or `ImportUtils`' memory path, as the existing importer tests set it up) on a temp memory file, then `HybridSearch` with `Scopes: ["user:local"]` returns it.
- [ ] **Step 2:** Run with `--filter "FullyQualifiedName~EmptyScopeReadTests"`; expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the standard test command; expected: pass.
- [ ] **Step 5:** Commit `fix(scope): read a stored empty scope as the default scope`.

### Task 3: Ingest stores its scope, and refresh keeps it

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Ingestion/HierarchicalIndex.cs`, `FileIngester.cs`
- Modify: `src/TotalRecall.Server/Handlers/KbIngestFileHandler.cs`, `KbRefreshHandler.cs`
- Modify: `src/TotalRecall.Cli/Commands/Kb/RefreshCommand.cs`
- Modify: `docs/configuration.md` (the `[scope]` entry)
- Test: `tests/TotalRecall.Infrastructure.Tests/IngestScopeTests.cs`; add cases to `KbIngestFileHandlerTests`, `KbRefresh*` tests (Server) and the CLI refresh tests; extend `tests/TotalRecall.Cli.Tests/TestSupport/FakeFileIngester.cs` to record `scope` in its file and directory calls

**Interfaces:**
- Consumes: `SqliteStore` blank-scope filling (Task 1).
- Produces: `CreateCollectionOpts(string Name, string SourcePath, string? Scope = null)`; `AddDocumentOpts(string CollectionId, string SourcePath, IReadOnlyList<ChunkInput> Chunks, string? Scope = null)`; both pass `Scope` to every `InsertEntryOpts` they create (collection, document, each chunk).

`FileIngester.IngestFile`: when `scope` is blank and `collectionId` is given, use that collection row's stored scope (`_index` or its store reads it); a blank result stays null and the store fills the default. `IngestDirectory` passes `scope` to `CreateCollection` and to each file.

`KbIngestFileHandler`: with no `scope` argument, pass null when a `collection` argument is given, else `_scopeDefault` as today.

Both refresh paths read the root row's `Scope` before deleting it and pass it (null when blank) to `IngestDirectory(sourcePath, null, scope)` or `IngestFile(sourcePath, null, scope)`.

`docs/configuration.md` says: `[scope] default` is stored on writes that name no scope, and rows with no scope count as it.

- [ ] **Step 1: Write failing tests.**
  - `IngestScopeTests.IngestDirectory_Scope_OnEveryRow`: real `SqliteStore` and `FileIngester`, `scope: "project:x"`; every `cold_knowledge` row has `project:x`.
  - `IngestScope_SearchFindsOnlyWithThatScope`: `HybridSearch` with `["project:x"]` returns rows, with `["user:local"]` returns none.
  - `IngestWithoutScope_FoundByDefault`.
  - `IngestFile_IntoScopedCollection_InheritsScope`: collection made with `project:x`, file ingested with `scope: null` → `project:x`; into a `''` collection → `user:local`.
  - Handler: with `collection` and no `scope`, the recording fake receives null; `WithoutScope_UsesConfiguredDefault` still passes.
  - Refresh (MCP and CLI): the fake ingester receives the root's `project:x`; a root with `''` passes null.
- [ ] **Step 2:** Run those tests; expected: FAIL.
- [ ] **Step 3:** Implement, and edit the docs.
- [ ] **Step 4:** Run `TR_GITSYNC_TESTS=1 dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, then the `FileIngesterTests` integration tests; expected: pass.
- [ ] **Step 5:** Commit `fix(kb): store the ingest scope and keep it on refresh`.
