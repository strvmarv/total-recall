# First run

What total-recall does the first time it starts, and how the engine gets onto the machine.

## Provisioning on first launch

total-recall is a prebuilt .NET 10 NativeAOT engine wrapped by a small Node launcher (`bin/start.js`) that picks the engine for the platform: `linux-x64`, `linux-arm64`, `osx-arm64` or `win-x64`. Intel Macs (`darwin-x64`) are not shipped; Apple Silicon is. The engine bundles its own SQLite, ONNX runtime, `sqlite-vec` extension and the `bge-small-en-v1.5` embedding model, so no `dotnet` runtime, `bun` or system SQLite is needed. Node.js 20 or later is needed for the launcher.

The npm package ships the engine for all four platforms, so an install through npm needs no download at run time.

A git-sourced plugin install (which is what the marketplace entry gives Claude Code) fetches the repository without `binaries/`, and git runs no install script, so the first launch downloads the engine. `bin/start.js` fetches the archive for the platform (about 100 MB, which includes the embedding model; 97 to 101 MB was observed for 4.7.0) from GitHub Releases and checks its sha256 against the release `provisioning.manifest.json`. The download runs inside the launcher: the MCP connection stays up the whole time, and any tool call meanwhile returns `{ "status": "not_ready", "phase": "provisioning" }`. Wait a few seconds and retry. When provisioning finishes the engine starts by itself and memory features come up with no restart. Until then the Claude Code hook that runs the engine (the per-prompt pinned-directive floor) stays silent: it never downloads or provisions anything, only the launcher does.

A download that fails for a reason that can clear up (the release for this version is not published yet, a network fault) is retried by the launcher itself, after 5, 10, 20 and 40 seconds and then every 60 seconds, for about 20 minutes. While it waits, the not-ready answer keeps `"phase": "provisioning"` and adds `attempt`, `error` and `retryInSeconds` (the seconds left until the next try). A fresh install made in the minutes between a version bump landing on `main` and the release being published (the marketplace entry follows `main`) therefore comes up by itself once the release is out. A checksum mismatch or a missing archive for the platform is not retried, and after the last try the launcher answers `"phase": "provisioning-failed"` with `"gaveUp": true` and stays that way until the MCP host is restarted. Any failure other than a checksum mismatch or a missing archive is retried, so a permanent local fault (a failed extract, a read-only plugin directory) costs a download per try until the tries run out. A download that stalls without failing is not retried: the launcher has no timeout on the archive download.

## What happens on first run

1. Creates `~/.total-recall/` if it is missing.
2. Creates the SQLite database and applies the schema migrations.
3. Loads the bundled `bge-small-en-v1.5` ONNX embedding model from `models/`. Nothing is downloaded for it at run time: it was fetched and sha256-verified at build time and ships inside the archive.
4. Imports existing memories from host tools (Claude Code, Copilot CLI, Cursor, Cline, OpenCode, Hermes) and deduplicates them by content hash.
5. Imports the project's docs (README, `docs/` and so on) into a `<project>-project-docs` knowledge-base collection.
6. Runs a quick smoke test (a 22-query benchmark) to check retrieval quality. A failure is reported by the next `session_start`.

Steps 4 to 6 start with the first `session_start` and run in the background. That call waits for the memories at most 3 seconds. A large project's docs can take many minutes: the other tools work meanwhile, and `session_start` and `status` show the progress in `backgroundTasks.loading`. If the session closes first, the next one goes on with what is left.

## Upgrading from 0.7.x

If you are upgrading from 0.7.x (TypeScript) to 0.8.x (.NET), the `AutoMigrationGuard` runs on first launch:

- Detects an existing TS-format database by the absence of the `.NET` schema marker.
- Renames the existing `total-recall.db` to `total-recall.db.ts-backup`. The original is **never deleted**.
- Runs the .NET MigrationRunner against a fresh database, then re-imports the TS data with re-embedding (the .NET tokenizer is canonical BERT BasicTokenization, slightly more accurate than the earlier hand-rolled WordPiece).
- If the migration is interrupted partway and both `total-recall.db` and `total-recall.db.ts-backup` are on disk, the next launch's guard handles all 5 partial-state cases automatically (since 0.8.0-beta.7).

To move the database to another location, see [Relocating the database](database-location.md).
