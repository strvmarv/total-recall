# Contributing to total-recall

total-recall is a **.NET 10 NativeAOT** plugin since 0.8.0 — a C# imperative shell + F# functional core, distributed as prebuilt per-platform binaries via npm with a thin Node launcher (`bin/start.js`). The TypeScript implementation that lived in `src/` through 0.7.x was stripped during the 0.7.2 → 0.8.0 cutover (see `CHANGELOG.md` for the strip history). This guide describes the current contributor workflow against the .NET tree.

---

## Getting Started

### Prerequisites

- **.NET 10 SDK** — pinned by `global.json` at the repo root (`{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}`). The projects target `net10.0`, declared once in `Directory.Build.props` at the repo root. Install from [dotnet.microsoft.com/download](https://dotnet.microsoft.com/download).
- **Node.js >= 20** — used only by `npm install` to pull the per-platform `sqlite-vec` native extension into `node_modules/`. The Infrastructure csproj's `<Content Include="node_modules/sqlite-vec-<rid>/vec0.*">` step copies the matching variant into the build output.
- **Model fetch** — run `sh scripts/fetch-bge-small.sh` once before building or running the ONNX integration tests. It downloads + SHA256-verifies the `bge-small-en-v1.5` ONNX model into `models/bge-small-en-v1.5/` (133 MB, not committed). Rerunning it is safe and cheap: a file that already verifies is not downloaded again, and it stops if the directory holds any file besides the two model files, `.verified` (which `dotnet test` writes) and `.DS_Store`.
- **ClientApp build (optional)** — the React SPA in `src/TotalRecall.Web/ClientApp/` is **not** built by default. `dotnet build` and the full test suite are Node-free. To build the SPA, run `npm ci && npm run build` inside `src/TotalRecall.Web/ClientApp/`, or pass `-p:BuildSpa=true` to `dotnet build`/`dotnet publish`, which runs those commands automatically. Release publishes always include `-p:BuildSpa=true`.

### Clone and build

```bash
git clone https://github.com/strvmarv/total-recall.git
cd total-recall
npm install                                          # pulls sqlite-vec native libs
dotnet restore src/TotalRecall.sln
dotnet build src/TotalRecall.sln --configuration Release
dotnet test src/TotalRecall.sln --no-build --configuration Release
```

The git sync tests that start git are skipped on a local run unless `TR_GITSYNC_TESTS=1` is set (see [Running Tests](#running-tests)).

Expected: build succeeds with **0 warnings, 0 errors**; all tests pass (without `TR_GITSYNC_TESTS=1` the git sync tests that start git show as skipped) across:

- `TotalRecall.Core.Tests` (F#, Expecto): tokenizer, decay, ranking, parsers — ~59 tests
- `TotalRecall.Cli.Tests` (xUnit): CLI commands — ~150 tests
- `TotalRecall.Server.Tests` (xUnit): MCP handlers, AutoMigrationGuard, lifecycle — ~324 tests
- `TotalRecall.Infrastructure.Tests` (xUnit): storage, embedding, importers, ingestion, eval — ~411 tests

### Local AOT publish (optional, for end-to-end testing)

```bash
dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj \
  -c Release -r linux-x64 -p:PublishAot=true
# (swap linux-x64 for linux-arm64, osx-arm64, or win-x64)
```

The published binary lives at `src/TotalRecall.Host/bin/Release/net10.0/<rid>/publish/total-recall` (or `total-recall.exe` on Windows). Smoke test:

```bash
SCRATCH=$(mktemp -d)
TOTAL_RECALL_DB_PATH="$SCRATCH/test.db" \
  src/TotalRecall.Host/bin/Release/net10.0/linux-x64/publish/total-recall status
rm -rf "$SCRATCH"
```

Expected output: tier counts, KB info, embedding model `bge-small-en-v1.5`, schema version 5+, exit 0.

The new `VerifyVecExtensionPublished` MSBuild target (added in 0.8.0-beta.6) runs after `dotnet publish` and emits an `<Error>` if `runtimes/vec0.{so,dylib,dll}` is missing from the publish output. If you ever see that error, run `npm ci` at the repo root and verify `node_modules/sqlite-vec-<rid>/vec0.*` exists for your target RID.

---

## Project layout

```
src/
├── TotalRecall.Core/             — F# functional core: pure functions, no I/O
│   ├── Types.fs                  — Tier, ContentType, Entry DUs (illegal states unrepresentable)
│   ├── Tokenizer.fs              — canonical BERT BasicTokenization + WordPiece
│   ├── Decay.fs                  — half-life-based decay scoring
│   ├── Ranking.fs                — hybrid vector + FTS score combination
│   ├── Parsers.fs                — code/markdown chunking parsers (regex, no AST)
│   ├── Chunker.fs                — chunk dispatch + overlap/budget enforcement
│   └── Config.fs                 — config record types + validation
│
├── TotalRecall.Infrastructure/   — C# imperative shell: I/O, framework dependencies
│   ├── Storage/                  — Microsoft.Data.Sqlite + sqlite-vec, Schema.cs (migrations 1..17)
│   ├── Embedding/                — Microsoft.ML.OnnxRuntime + Microsoft.ML.Tokenizers
│   ├── Importers/                — ClaudeCode, CopilotCli, Cursor, Cline, OpenCode, Hermes, ProjectDocs
│   ├── Ingestion/                — file ingester, hierarchical index, chunking dispatch
│   ├── Search/                   — vector search, FTS search, hybrid ranking
│   ├── Telemetry/                — retrieval event log, compaction log, import log
│   ├── Eval/                     — benchmark runner, comparison metrics, snapshot store
│   ├── Diagnostics/              — ExceptionLogger.LogChain (walks InnerException chain, AOT-safe)
│   └── Config/                   — TOML loader, defaults.toml as embedded resource
│
├── TotalRecall.Server/           — JSON-RPC stdio MCP server, 47 core tool handlers (58–59 with mode-dependent tools)
│   ├── McpServer.cs              — request dispatch, lifecycle, error translation
│   ├── Handlers/                 — one file per MCP tool (memory_*, kb_*, eval_*, session_*, status, …)
│   └── AutoMigrationGuard.cs     — 5-state migration state machine (TS → .NET on first launch)
│
├── TotalRecall.Cli/              — CLI command surface (Spectre.Console rendering)
│   ├── CliApp.cs                 — entry point, --version, command dispatch
│   └── Commands/                 — Status, Migrate, Memory/{Get,Update,…}, Kb/{List,Refresh,…}, Config/{Get,Set}
│
└── TotalRecall.Host/             — composition root, AOT entry point
    ├── Program.cs                — Main(), DI wiring, migration guard, server start
    └── TotalRecall.Host.csproj   — PublishAot=true, runtimes/vec0.* verification target

tests/
├── TotalRecall.Core.Tests/       — Expecto + FsCheck (F# functional core tests)
├── TotalRecall.Cli.Tests/        — xUnit (CLI commands)
├── TotalRecall.Server.Tests/     — xUnit (MCP handlers + AutoMigrationGuard state machine)
└── TotalRecall.Infrastructure.Tests/ — xUnit (storage, embedding, importers, eval)

bin/start.js                      — MCP bootstrap shim entry point (IS the MCP server; provisions + proxies)
bin/shim/                         — shim modules: jsonrpc-stdio, state, server-surface, provisioner,
                                    engine-proxy, orchestrator (+ *.test.js, fixtures/)
catalog.json                      — committed static tools/list (local/sqlite surface); regenerate with
                                    `dotnet run --project src/TotalRecall.Host -- dump-catalog > catalog.json`
scripts/fetch-binary.js           — download helper (shared by postinstall + shim provisioner)
scripts/postinstall.js            — npm postinstall hook (delegates to fetch-binary)
scripts/verify-binaries.js        — prepublishOnly safety check (4 RIDs present)
.github/workflows/dotnet-ci.yml   — push/PR CI: dotnet build + test + shim tests + catalog drift guard
.github/workflows/release.yml     — v* tag CI: version check, then 4-platform AOT matrix + npm publish + GitHub Release
                                    (also generates and attaches provisioning.manifest.json)
.github/workflows/pr-title.yml    — pull request title check (`type(scope)!: subject`, scripts/check-pr-title.js)
.github/workflows/commit-title.yml — reports a commit on main whose subject is not conventional (scripts/check-commit-subject.js)
.github/workflows/release-please.yml — opens and updates the release PR; a manual run with a version forces one (a beta)
.github/workflows/release-tag.yml — tags the merged release PR once CI passed, then finishes the release after `Release`
```

---

## Adding a New Host Tool Importer

Host importers detect a specific tool's presence, scan its memory files, and migrate them into total-recall on first run. They're run by the background loader that `session_start` starts (and by `import_host`), and deduplicated via `import_log` (content hash → entry id).

### 1. Implement `IImporter`

The interface lives in `src/TotalRecall.Infrastructure/Importers/IImporter.cs`. The contract:

```csharp
public interface IImporter
{
    string Name { get; }
    bool Detect();
    ImportScanResult Scan();
    Task<ImportResult> ImportMemoriesAsync(ISqliteStore store, IEmbedder embedder, string? project, CancellationToken ct);
    Task<ImportResult> ImportKnowledgeAsync(ISqliteStore store, IEmbedder embedder, CancellationToken ct);
}
```

Create `src/TotalRecall.Infrastructure/Importers/MyToolImporter.cs`:

```csharp
using System.Security.Cryptography;
using System.Text;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Importers;

public sealed class MyToolImporter : IImporter
{
    public string Name => "my-tool";

    private static readonly string MyToolDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".my-tool");

    public bool Detect() => Directory.Exists(MyToolDir);

    public ImportScanResult Scan()
    {
        if (!Detect()) return new ImportScanResult(0, 0, 0);
        var files = Directory.GetFiles(MyToolDir, "*.md").Length;
        return new ImportScanResult(MemoryFiles: files, KnowledgeFiles: 0, SessionFiles: 0);
    }

    public async Task<ImportResult> ImportMemoriesAsync(
        ISqliteStore store,
        IEmbedder embedder,
        string? project,
        CancellationToken ct)
    {
        var result = new ImportResult();
        if (!Detect()) return result;

        foreach (var file in Directory.GetFiles(MyToolDir, "*.md"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = (await File.ReadAllTextAsync(file, ct)).Trim();
                if (string.IsNullOrEmpty(raw)) { result.Skipped++; continue; }

                var hash = ComputeHash(raw);
                if (store.ImportLogContains(hash)) { result.Skipped++; continue; }

                var id = Guid.NewGuid().ToString();
                var embedding = await embedder.EmbedAsync(raw, ct);

                store.InsertWithEmbedding(new EntryRecord
                {
                    Id = id,
                    Content = raw,
                    Tier = "warm",
                    ContentType = "memory",
                    SourceTool = Name,
                    Source = file,
                    Project = project,
                }, embedding);

                store.ImportLogInsert(new ImportLogEntry(
                    Id: Guid.NewGuid().ToString(),
                    SourceTool: Name,
                    SourcePath: file,
                    ContentHash: hash,
                    EntryId: id,
                    Tier: "warm",
                    ContentType: "memory"));

                result.Imported++;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        return result;
    }

    public Task<ImportResult> ImportKnowledgeAsync(ISqliteStore store, IEmbedder embedder, CancellationToken ct)
        => Task.FromResult(new ImportResult()); // my-tool has no separate knowledge files

    private static string ComputeHash(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(bytes);
    }
}
```

> **Imports.** The example above shows the shape, not the final code: an importer should not mint a random id
> or insert into the store itself. Route each file through `ImportUtils.ImportMarkdownFile`, or
> `ImportUtils.ImportEntry` directly for a custom format, with an `IImportWriter`. Both derive the id from the
> import hash, for memory and knowledge alike, so the same host source is the same entry on every machine, and
> the next run completes a half-finished import.

### 2. Register the importer

Add it to the list in `HostImporters.Create` (`src/TotalRecall.Infrastructure/Importers/HostImporters.cs`), which the server's background loader, `import_host` and `import-host` all use, and to `ValidSources` in `src/TotalRecall.Cli/Commands/ImportHostCommand.cs`.

### 3. Add tests

Create `tests/TotalRecall.Infrastructure.Tests/Importers/MyToolImporterTests.cs` mirroring `ClaudeCodeImporterTests.cs`. Cover at minimum: detect-true / detect-false, empty scan, dedup against existing import_log entries, and at least one round-trip insert with assertion on the resulting entry shape.

---

## Adding a New Content Type

Content types (currently `"memory"` and `"knowledge"`) classify what kind of information an entry holds. Each tier has separate tables per content type (`hot_memories`, `hot_knowledge`, etc.).

### 1. Extend the F# union

In `src/TotalRecall.Core/Types.fs`:

```fsharp
type ContentType =
    | Memory
    | Knowledge
    | MyNewType   // <- add here
```

### 2. Add a schema migration

Schema changes go through the `MigrationRunner` in `src/TotalRecall.Infrastructure/Storage/Schema.cs`. **Do not modify existing migrations** — they're frozen and applied sequentially based on `_schema_version`. Instead, add a new function to the migrations array:

```csharp
// Migration 6: add my-new-type tier tables
private static void Migration6_AddMyNewTypeTables(SqliteConnection conn)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS hot_my_new_type (
            id TEXT PRIMARY KEY,
            content TEXT NOT NULL,
            -- ... mirror the columns from hot_memories
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS hot_my_new_type_vec USING vec0(...);
        -- repeat for warm_my_new_type, cold_my_new_type
    ";
    cmd.ExecuteNonQuery();
}
```

Then register it in the migrations array in lockstep with the version number. The framework runs each migration inside a transaction; partial failures roll back.

### 3. Wire it through the table-name lookup

The canonical table-name lookup in `Schema.cs` (`TableName(Tier, ContentType)`) and the `ContentTableNames[]` array used by `AutoMigrationGuard.InspectDbFormat` for partial-state detection both need updating.

### 4. Add tests

`tests/TotalRecall.Infrastructure.Tests/SchemaTests.cs` for the migration; `tests/TotalRecall.Server.Tests/AutoMigrationGuardTests.cs` for the partial-state detection.

---

## Adding a New Chunking Parser

Chunking lives in `src/TotalRecall.Core/Chunker.fs` (F#, pure). Per-language parsers are in `Parsers.fs`. Adding a new format means extending the parser surface and the dispatch.

### 1. Implement the parser

In `src/TotalRecall.Core/Parsers.fs`:

```fsharp
module Parsers

type Chunk = {
    Content: string
    StartLine: int
    EndLine: int
    HeadingPath: string list option
    SymbolName: string option
    SymbolKind: string option
}

let parseMyFormat (content: string) (maxTokens: int) : Chunk list =
    // Split content into logical units, build Chunk records.
    // Each chunk needs: Content, StartLine, EndLine.
    // Optional: HeadingPath (for outline-like formats), SymbolName/Kind (for code-like formats).
    content.Split("\n---\n", System.StringSplitOptions.None)
    |> Array.toList
    |> List.mapi (fun i text ->
        { Content = text
          StartLine = i + 1
          EndLine = i + text.Split('\n').Length
          HeadingPath = None
          SymbolName = None
          SymbolKind = None })
```

### 2. Register the parser in the chunker dispatch

In `Chunker.fs`, add your file extensions to the dispatch:

```fsharp
let chunk (content: string) (filePath: string) (opts: ChunkOptions) : Chunk list =
    let ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant()
    match ext with
    | ".md" | ".markdown" -> Parsers.parseMarkdown content opts.MaxTokens
    | ".cs" | ".fs" | ".ts" | ".js" | ".py" | ".go" -> Parsers.parseCode content filePath opts.MaxTokens
    | ".myext" | ".myfmt" -> Parsers.parseMyFormat content opts.MaxTokens   // <- add here
    | _ -> Parsers.parseParagraphs content opts.MaxTokens
```

### 3. Add tests

Create `tests/TotalRecall.Core.Tests/ParsersTests.fs` test cases (Expecto). Test at minimum: empty input, single section, multiple sections, sections exceeding `maxTokens`.

---

## Running Tests

Run all tests once:

```bash
dotnet test src/TotalRecall.sln --no-build --configuration Release
```

The git sync tests that start git are skipped on a local run unless `TR_GITSYNC_TESTS=1` is set (they always run when `CI` is set; the `/develop` verify turns them on only when the branch touches git sync code or the SQLite write path). A change to git sync code, or to how `SqliteStore` writes rows, must be tested with it on, for example `TR_GITSYNC_TESTS=1 dotnet test src/TotalRecall.sln --no-build --configuration Release`. A test that starts git must carry `[GitFact]`, `[GitTheory]`, `[GitShFact]` or `[NonRootShFact(RequiresGit = true)]` so that it is gated.

Run a specific test project:

```bash
dotnet test tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj
dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj
```

Run a specific test by filter:

```bash
dotnet test src/TotalRecall.sln --filter "FullyQualifiedName~AutoMigrationGuard"
```

With `TR_GITSYNC_TESTS=1` (or `CI`) set, the Infrastructure test project is process-heavy: the git sync tests start many `git` processes. On macOS its tests use the real git behind Apple's `/usr/bin/git` stub when that stub is the first `git` on `PATH` (the test project puts a temporary prefix with the real git first on the test process's own `PATH`; nothing outside the test run is changed). To see which git a run used, run `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ActiveGit" --logger "console;verbosity=normal"`; the `ActiveGit` test's name in the output carries it. Every run, at the default log level, also prints the git in use in the name of the skipped `git in use [...]` test.

For F# tests (Expecto), the project's test runner is invoked the same way — `dotnet test` works uniformly across xUnit (C#) and Expecto (F#) projects.

### Shim tests (Node, independent of .NET)

The MCP bootstrap shim (`bin/shim/`) has its own Node test suite using the built-in `node:test` runner:

```bash
npm run test:shim
```

This runs the Node tests listed in `SHIM_TEST_TARGETS` in `scripts/run-shim-tests.js` (the directories and files it names; add a new test file there when it sits outside them) — no .NET SDK or built binary required. The runner hands `node --test` explicit file paths, so the command works on Node 20 and later (`node --test <directory>` fails on Node 24), and extra options go after `--`, for example `npm run test:shim -- --test-name-pattern=<name>`. The `develop` profile runs the same command. Run this when changing anything under `bin/shim/`, `bin/start.js`, `scripts/fetch-binary.js`, `scripts/sync-version.js` or `.github/workflows/release.yml`.

### Regenerating catalog.json

`catalog.json` (repo root) is the static `tools/list` payload the shim serves before the engine is ready. Regenerate it after adding, removing, or renaming MCP tool handlers:

```bash
dotnet run --project src/TotalRecall.Host -- dump-catalog > catalog.json
```

CI runs a "Catalog drift guard" step that regenerates and diffs this file — the build fails if they differ. Always commit the updated `catalog.json` alongside handler changes.

### Provisioning manifest

`provisioning.manifest.json` is generated and attached to each GitHub Release by `.github/workflows/release.yml` — it is **not committed** to the repo. It contains the sha256 digest for each per-RID archive; the shim verifies downloads against it. You do not need to create or edit it manually.

---

## Running Benchmarks

Once the MCP server is running and connected to your coding assistant, use the eval commands:

```
/total-recall:commands eval                      # Live retrieval metrics for current session
/total-recall:commands eval --benchmark          # Run synthetic benchmark suite
/total-recall:commands eval --snapshot baseline  # Save current config as a named baseline
/total-recall:commands eval --compare baseline   # Compare current config against saved baseline
```

Real query misses captured as benchmark candidates are added to the benchmark suite with the `eval_grow` tool or the CLI (`total-recall eval grow list`, then `total-recall eval grow resolve --accept <id1,id2,...> --reject <id1,id2,...>`), or with `/total-recall:commands eval grow`.

Or run the benchmark CLI directly (without MCP):

```bash
total-recall eval benchmark
```

A PR that changes retrieval logic, scoring, or compaction thresholds must include a `--benchmark` run showing no regression against the `baseline` snapshot.

---

## PR Requirements

Before opening a pull request:

1. **Build clean** — `dotnet build src/TotalRecall.sln --configuration Release` exits 0 with **0 warnings** (CS1998 in test files OK only if pre-existing).
2. **Tests pass** — `dotnet test src/TotalRecall.sln --no-build` (with `TR_GITSYNC_TESTS=1` if you touched git sync code) exits 0 with all tests green. Current baseline: 944 passing.
3. **AOT publish smoke test** (if you touched anything in the publish path) — `dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r linux-x64 -p:PublishAot=true` produces a binary that runs `status` against a scratch DB without errors.
4. **Benchmark does not regress** — run `/total-recall:commands eval --compare baseline` and include the output in your PR description if you changed retrieval, scoring, or compaction logic.
5. **New behavior is tested** — new importers, parsers, and content types all require corresponding test files in the matching `tests/TotalRecall.*.Tests/` project.
6. **Plugin manifest version sync** — the `version` field must match across all ten files: `package.json`, `package-lock.json` (two fields), `.claude-plugin/plugin.json`, `.github/plugin/plugin.json`, `.cursor-plugin/plugin.json`, `.codex-plugin/plugin.json`, `hermes-plugin/plugin.yaml`, `.release-please-manifest.json`, `paseo/package.json` and `paseo/package-lock.json` (two fields). A contributor normally touches none of them: release-please writes them in the release pull request. For a release by hand (the fallback, see "Release flow" in `AGENTS.md`) don't edit them by hand either: run `node scripts/sync-version.js <version>`, which sets all of them, and `node scripts/sync-version.js --check` (also run by CI) verifies them. A maintainer forces a version, such as a beta, from Actions, Release PR, Run workflow, with the version typed in; that release still needs at least one `feat`, `fix`, `perf` or `refactor` commit since the last release, because the tag message is built from the Added, Changed and Fixed sections (see "Release flow" in `AGENTS.md`). The canonical list (with exclusions) is the "Version sync" standing rule in `AGENTS.md`. The binary's own version is stamped from the git tag by the release workflow — nothing to edit in-repo.
7. **No `Co-Authored-By: Claude ...` trailers** in commit messages. Project-wide rule.
8. **A conventional pull request title** — the title is `type(scope)!: subject`, for example `fix(shim): keep the connection open while the engine restarts`. It becomes the commit message on `main` (pull requests are squash-merged with the title as the commit message and no body), and release-please reads it to decide the next release and write the changelog; the `PR title` check fails a title that does not fit. It runs on `pull_request`, so a pull request can edit the check that judges it, and `Commit title` reports after the merge a squash commit on `main` whose subject is not conventional (it blocks nothing; check the title yourself before you merge). Pick the type for what the change does to users: `feat` for something new they can see (a minor release), `fix` for a bug (a patch), `refactor` or `perf` for a user-visible change that is neither (a patch release, listed under Changed), and `docs`, `test`, `build`, `ci`, `chore` or `style` for a change that ships no behaviour (no release). Add `!` after the type or scope (`feat!: ...`) for a breaking change, which makes a major release (a `BREAKING CHANGE:` footer would also, but the squash commit has no body, so write the `!`). `revert` is also accepted; a title GitHub generates (`Revert "..."`) or a bot's (`Bump x from 1 to 2`) must be renamed to fit. Commits inside the branch can say anything; only the title counts.

If you're adding a new host tool importer, include the `Detect()` logic rationale in your PR description — false positives will silently corrupt imports for users who don't have the tool installed.
