# Streaming memory export and import Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `total-recall memory export` and `memory import` work on a database of any size (#258).

**Architecture:** The store gains a row-at-a-time read and a read snapshot, both as default `IStore` methods that only `SqliteStore` overrides. Export writes the version 1 JSON envelope entry by entry to a `TextWriter`; `--out` goes through a temp-file target. Import reads the `entries` array one element at a time with `Utf8JsonReader`, in two passes.

**Tech Stack:** .NET 10 NativeAOT, C#, Microsoft.Data.Sqlite, System.Text.Json (`Utf8JsonReader`, `JsonDocument`), xUnit.

**Spec:** `docs/superpowers/specs/2026-12-23-memory-export-large-db-design.md` (read it; it is read-only).

## Global Constraints

- The file format stays version 1 with the same fields; output is byte-for-byte what it was for the same data, compact and `--pretty` (`exported_at` aside).
- NativeAOT: no reflection serialization.
- Import's duplicate rules and tier, sticky and content-type fallbacks do not change.
- Memory grows with entry count only by an id and a hash per entry, never with total content size. Same entry count, ten times the content: peak rises by less than 200 MB plus five times the largest entry.
- The `memory_export` / `memory_import` MCP handlers are not changed.
- Commits: conventional subject, no AI attribution or `Co-Authored-By` trailer.
- Tests: `dotnet test tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj` (and `tests/TotalRecall.Infrastructure.Tests` for Task 1). A worktree needs `npm ci --ignore-scripts` and `sh scripts/fetch-bge-small.sh` once before building tests.

## Review Focus

- `--out` naming a path in a directory that does not exist, or a bare file name: directories are created as before, a bare name works (Task 3).
- `--out` naming a directory: exit 1 with a message, nothing deleted or left behind (Task 3).
- An empty file, or a top-level array: rejected with the existing messages, nothing written (Task 4, 5).
- An entry far larger than the read buffer whose bytes split a multi-byte character or escape at a boundary (Task 4).
- A lone surrogate escape in `content` late in the file: nothing written (Task 5).

---

### Task 1: Row-at-a-time reads and a read snapshot

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Storage/IStore.cs`, `src/TotalRecall.Infrastructure/Storage/SqliteStore.cs`, `src/TotalRecall.Infrastructure/Storage/SqlRows.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Storage/SqliteStoreStreamingTests.cs` (no `Integration` trait)

**Interfaces:**
- Produces on `IStore`: `IEnumerable<Entry> Enumerate(Tier tier, ContentType type) => List(tier, type);` and `IDisposable? BeginReadSnapshot() => null;`
- `SqliteStore.Enumerate` yields from an open `SqliteDataReader` in `List`'s default order (`created_at DESC`), using the same row mapping as `ReadAll`. `SqliteStore.BeginReadSnapshot` returns `_conn.BeginTransaction(deferred: true)`.

- [ ] **Step 1: Write failing tests**, each on a temp database file:
  - `Enumerate_YieldsSameRowsInSameOrderAsList`: three rows; `Assert.Equal(store.List(t, c).Select(e => e.Id), store.Enumerate(t, c).Select(e => e.Id))`.
  - `IsSticky_WorksDuringEnumerationInsideASnapshot`: begin the snapshot, take the first row, call `IsSticky`; no exception, and the enumeration then continues.
  - `ReadSnapshot_HidesAWriteFromAnotherConnection_AndDoesNotBlockIt`: begin snapshot, read `hot_memory`; a second connection moves a `hot_memory` row to `warm_memory` with `Move` (must not throw); inside the snapshot the row is still in hot and absent from warm; after dispose it is in warm.
- [ ] **Step 2: Run, expect compile failure.**
- [ ] **Step 3: Implement.** `SqlRows.IsStickyRow` must set `cmd.Transaction` only when `tx` is not null: assigning null clears the pending transaction that `CreateCommand` picked up, and Microsoft.Data.Sqlite then throws. `Enumerate` leaves `cmd.Transaction` as `CreateCommand` set it.
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** `feat: read store rows one at a time inside a snapshot (#258)`.

### Task 2: Stream the export

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Memory/EnvelopeWriter.cs`
- Modify: `src/TotalRecall.Cli/Commands/Memory/ExportCommand.cs`
- Test: `tests/TotalRecall.Cli.Tests/Commands/Memory/ExportStreamingTests.cs`

**Interfaces:**
- Consumes: `Enumerate`, `BeginReadSnapshot` (Task 1).
- Produces: `internal sealed class EnvelopeWriter(TextWriter output, bool pretty)` with `void Start(long exportedAtMs)`, `void Write(Tier tier, ContentType type, Entry entry, bool sticky)`, `void End()`; `int Count`. `ExportCommand.SerializeEnvelope` is removed (move `AppendEntry` and its helpers into the writer).

- [ ] **Step 1: Characterization tests against the current code** (they must pass before the change): `Output_Compact_IsUnchanged` and `Output_Pretty_IsUnchanged`, two entries with tags, metadata and null fields, comparing the whole string with `exported_at`'s number replaced by `0`, and `Output_Empty_IsUnchanged`. Run, expect PASS. Commit.
- [ ] **Step 2: Write failing tests:**
  - `WritesEachEntrySeparately`: a `TextWriter` recording each write; three 10,000-character entries; no single write is over 11,000 characters.
  - `NeverCallsList`: a `SqliteStore` wrapper implementing `IStore` whose `List` throws and that forwards `Enumerate`, `BeginReadSnapshot`, `IsSticky`; exit 0, three entries.
  - `RowsMovedDuringExport_AppearExactlyOnce`: file database with a `hot_memory` row and a `cold_memory` row; on the first entry write (the hot row), a second connection moves that row to warm and the cold row to hot. Each id appears exactly once (without a snapshot the first is written twice and the second is lost).
- [ ] **Step 3: Implement.** The `--out` message keeps its text and uses `EnvelopeWriter.Count`. Add `<InternalsVisibleTo Include="TotalRecall.Cli.Tests" />` to `src/TotalRecall.Cli/TotalRecall.Cli.csproj` (the new types are internal and Task 4 tests one directly). Take the snapshot before the first table and hold it to the end. One `StringBuilder` per entry. Stdout path writes straight to `_out ?? Console.Out` and ends with `WriteLine()` as today. `--out` temporarily writes through a `StreamWriter(path, false, new UTF8Encoding(false))` with no trailing newline (Task 3 replaces the target).
- [ ] **Step 4: Run all export tests, expect PASS.**
- [ ] **Step 5: Commit** `fix: stream memory export instead of building it in memory (#258)`.

### Task 3: A safe `--out` target and Ctrl+C

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Memory/ExportTarget.cs`
- Modify: `src/TotalRecall.Cli/Commands/Memory/ExportCommand.cs`
- Test: `tests/TotalRecall.Cli.Tests/Commands/Memory/ExportTargetTests.cs`

**Interfaces:**
- Produces: `internal sealed class ExportTarget : IDisposable` with `static ExportTarget Open(string path)`, `TextWriter Writer`, `void Commit()`. `Dispose` without `Commit` deletes the temp file. Its XML doc records the known limit: on Windows through the npm launcher, Ctrl+C kills the engine outright, so a temp file can stay (the existing target is untouched).
- `public Task<int> RunAsync(string[] args, CancellationToken ct)` on `ExportCommand`; `RunAsync(args)` wraps it in `CancelKeyScope.RunAsync`. The token is checked before each entry; cancel prints `memory export: cancelled` to stderr, exit 1.

Rules, in order:
1. Create missing parent directories. When the given full path starts with `/dev/`, `/proc/` or `\\.\`, it is a direct write; do not resolve links (`/dev/stdout` on a pipe resolves to a name that cannot be opened). Otherwise, only when `new FileInfo(full).LinkTarget` is not null (`ResolveLinkTarget` throws for a missing path), resolve with `File.ResolveLinkTarget(full, returnFinalTarget: true)`; the resolved path is the target (it may not exist).
2. Direct write (no temp file, `Commit` only flushes) also when the resolved path starts with one of those prefixes, or when the target exists and opening it for writing without truncating gives a stream with `CanSeek == false` (reuse that stream: a FIFO blocks on open until read). A direct write opens the path as given with `FileMode.Create`, as `File.WriteAllText` does today (never `SetLength(0)`, which `/dev/null` rejects); the probe stream is reused only when it is not seekable.
3. Otherwise temp file `<target>.<Path.GetRandomFileName()>.tmp`, created with `FileStreamOptions.UnixCreateMode = UserRead | UserWrite` (not set on Windows).
4. Cancellation: `ExportTarget` has `void Abandon()`, which deletes the temp file (safe to call twice; the temp is opened with `FileShare.Delete`). The export registers it on the token (`ct.Register`), so it runs synchronously inside the first Ctrl+C. This matters because through the npm launcher one Ctrl+C arrives twice (`bin/shim/direct.js`) and the second press ends the process before any `Dispose`.
5. `Commit`: flush and close; on Unix set the temp's mode to the existing target's mode, or for a new target to the mode of a probe file created with default options and then deleted; then `File.Move(temp, target, overwrite: true)`.

- [ ] **Step 1: Write failing tests** (Unix-only ones return early on Windows): `FailedExport_LeavesExistingFileUnchanged_AndNoTempFile` (store whose `IsSticky` throws on the second hot row), `CancelledExport_LeavesExistingFileUnchanged` (token cancelled), `Cancel_DeletesTheTempFileImmediately` (on an open `ExportTarget` with the export's registration, `Cancel()` then assert no temp file before any `Dispose`), `SymlinkIntoDev_IsWrittenDirectly` (a symlink to `/dev/null` stays a symlink, exit 0), `DevPathToAFile_IsTruncated` (where `/dev/fd/<n>` of an open longer file can be opened: no trailing bytes), `Symlink_StaysASymlink_AndTargetIsReplaced`, `ExistingMode_IsKept` (0600 and 0640), `NewFile_GetsTheDefaultMode` (equals a `File.WriteAllText` file's mode), `Fifo_IsWrittenDirectly` (`mkfifo` via `Process`, a reader task; the path is still a FIFO), `DevNull_Succeeds`, `MissingDirectory_IsCreated`, `BareFileName_Works`, `DirectoryAsTarget_Exit1_NothingLeft`.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run all export tests, expect PASS.**
- [ ] **Step 5: Commit** `fix: replace the --out file only after a whole export (#258)`.

### Task 4: Read the envelope one entry at a time

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Memory/EnvelopeReader.cs`
- Test: `tests/TotalRecall.Cli.Tests/Commands/Memory/EnvelopeReaderTests.cs`

**Interfaces:**
- Produces: `internal sealed class EnvelopeReader : IDisposable` with `static EnvelopeReader Open(string path, int bufferSize = 64 * 1024)` and `IEnumerable<JsonElement> ReadEntries()`, callable twice (each call starts from the beginning). Each element is `Clone()`d or valid until the next one; say which in the XML doc.
- Errors: `JsonException` for invalid JSON; `InvalidDataException("Export file missing entries array")` when the root is not an object with an `entries` array; `InvalidDataException` for a second `entries` property. I/O errors surface from `Open` as they are.

Behaviour:
- Encoding: detect a BOM (UTF-32 LE/BE before UTF-16 LE/BE, then UTF-8), default UTF-8, and read through `Encoding.CreateTranscodingStream(source, detected, new UTF8Encoding(false))` so invalid bytes become U+FFFD. Skip the BOM.
- `!CanSeek`: copy to a temp file first, owner-only; on Unix delete its name as soon as it is open, on Windows use `FileOptions.DeleteOnClose`.
- `JsonReaderOptions.MaxDepth = 128`. Keep a `JsonReaderState` across refills; test an element is complete with `TrySkip` on a copy of the reader before `JsonDocument.ParseValue`; double the buffer when one value does not fit. Read to the end of the document after the array, so trailing garbage or truncation throws.

- [ ] **Step 1: Write failing tests** with `bufferSize: 16`: compact and `--pretty` envelopes; a 1 MB content of mixed multi-byte characters and `\uXXXX` escapes round-trips; `entries` before or after other properties; UTF-8 with BOM, UTF-16 LE and BE, UTF-32; invalid UTF-8 byte reads as U+FFFD; metadata nested 70 deep reads; truncated file, trailing garbage, empty file throw `JsonException`; top-level array and `{}` throw the missing-entries message; two `entries` throw; second `ReadEntries()` yields the same; (Unix) a FIFO input yields its entries twice.
- [ ] **Step 2: Run, expect compile failure.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** `feat: read an export file one entry at a time (#258)`.

### Task 5: Stream the import

**Files:**
- Modify: `src/TotalRecall.Cli/Commands/Memory/ImportCommand.cs`
- Test: `tests/TotalRecall.Cli.Tests/Commands/Memory/ImportCommandTests.cs`

**Interfaces:**
- Consumes: `EnvelopeReader` (Task 4), `IStore.Enumerate` (Task 1).

Behaviour:
- Pass 1, before the store is opened: for every entry, run the same field mapping as pass 2 (content, id, tier, sticky, content type, all optional strings, tags, metadata) so every string the import uses is decoded. Any `JsonException`, `InvalidDataException` or `InvalidOperationException` exits 1 with nothing written. Messages: `memory import: Failed to read file: …` (I/O), `memory import: Invalid JSON in export file: …`, `memory import: Export file missing entries array`.
- Existing rows come from `Enumerate`; keep ids and SHA-256 of the UTF-8 content, never content.
- Pass 2 per entry: skip rules as now; embed; `Insert`; `SetSticky`; `InsertEmbedding`. `--dry-run` counts only.
- Output messages and exit codes are unchanged.

- [ ] **Step 1: Write failing tests:** `LateInvalidJson_ImportsNothing` (two good entries then truncation: `InsertCalls` empty, exit 1), `LateLoneSurrogate_ImportsNothing`, `EmptyFile_ReturnsExit1`, `NeverCallsList` (store wrapper whose `List` throws), `EmbedsBeforeInsert` (embedder that throws: `InsertCalls` empty), `Utf16File_Imports`.
- [ ] **Step 2: Run.** `NeverCallsList`, `EmbedsBeforeInsert` and `LateLoneSurrogate_ImportsNothing` FAIL. `LateInvalidJson_ImportsNothing`, `EmptyFile_ReturnsExit1` and `Utf16File_Imports` are characterization tests: they pass before and after.
- [ ] **Step 3: Implement.** Give `FakeStore` an `Enumerate` only if the wrapper needs it.
- [ ] **Step 4: Run all import and export tests, expect PASS** (the round-trip test included).
- [ ] **Step 5: Commit** `fix: stream memory import and compare content by hash (#258)`.

### Task 6: Show the options in `--help`

**Files:**
- Modify: `src/TotalRecall.Cli/CliApp.cs` (`ICliCommand`, `PrintCommandHelp`), `ExportCommand.cs`, `ImportCommand.cs`
- Test: `tests/TotalRecall.Cli.Tests/CliAppTests.cs`

**Interfaces:**
- Produces: `string? Usage => null;` on `ICliCommand`; `PrintCommandHelp` prints a blank line and `Usage` after the description when set. Export's and import's existing `PrintUsage` print the same string.
- Export: `Usage: total-recall memory export [--tiers hot,warm,cold] [--types memory,knowledge] [--out path] [--pretty]`. Import: `Usage: total-recall memory import <path> [--dry-run]`.

- [ ] **Step 1: Write failing tests:** `MemoryExportHelp_ListsOptions` (contains `--tiers`, `--types`, `--out`, `--pretty`), `MemoryImportHelp_ListsOptions` (contains `<path>`, `--dry-run`).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run all CLI tests, expect PASS.**
- [ ] **Step 5: Commit** `fix: list the export and import options in --help (#258)`.

### Task 7: Scale check by hand

No product code. Everything under a new temporary directory, with `TOTAL_RECALL_HOME` pointing into it; never the person's own database.

- [ ] **Step 1:** Publish the engine (`dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r osx-arm64`).
- [ ] **Step 2:** Make two databases of 3,000 `cold_knowledge` rows each, one with 50,000 and one with 510,000 characters per row (0.15 and 1.53 billion), rows distinct.
- [ ] **Step 3:** For each: `memory export --out`, then `memory import` into an empty home, then import a one-entry file into the large database; record entry counts, exit codes, time and peak memory (`/usr/bin/time -l`).
- [ ] **Step 4:** Check the bound in Global Constraints for export and import. A miss is a defect to fix, not to record.
- [ ] **Step 5:** Put the numbers in the report for the pull request body. Delete the temporary directory.
