# Privacy Policy

**total-recall** — last updated November 2026

---

## Summary

By default, total-recall stores all data **locally on your machine** and sends no memory or usage data to any analytics service or third party. Apart from a periodic version check to `api.github.com`, about once a day (it sends only the version of total-recall you run, in its User-Agent header, GitHub sees your IP address as for any request, and `updates.check = false` turns it off), and, on Claude Code only, the panel's lists of the open issues and the open pull requests of the repository you work in (item 6 below, which names the repository to GitHub, under your own `gh` login when you have one, and has a switch for each list), and, in the Paseo plugin only, the same two lists on its `Work` tab while that tab is open (item 7), the plugin has no network activity except the cases described under "What data leaves your machine" below, including the configurations you can opt in to.

---

## What data is collected and where it is stored

By default, total-recall stores the following data in a SQLite database on your local filesystem (default: `~/.total-recall/total-recall.db`):

| Data | Purpose |
|------|---------|
| Memories you store explicitly via `memory_store` | Persist context across sessions |
| Memories auto-imported from other AI tools (Claude Code, Copilot CLI, Cursor, Cline, OpenCode) | Consolidate existing memory into one store |
| Knowledge base documents you ingest via `kb_ingest_file` / `kb_ingest_dir` | Semantic retrieval of your own docs |
| Vector embeddings of the above | Semantic similarity search (computed locally by default) |
| Session metadata (timestamps, access counts, compaction log) | Tier management and eval reporting |
| Retrieval event logs | Local eval framework (`eval_report`, `eval_compare`) |
| Config snapshots | Track how config changes affect retrieval quality |
| Transcript archive (opt-in, off by default): once you turn it on, from then on each session start reads the session files of Claude Code and pi in the background (and `total-recall transcripts backfill` does the same on demand; the running session's file is also read just before a transcript tool runs) and keeps the dialogue of your interactive Claude Code and pi sessions (your prompts, the assistant's replies, one-line stubs of tool calls and the error output of failed ones, with known secret shapes redacted), plus a little metadata per session (working directory, project, title, times); automated sessions (subagent runs and one-shot runs such as `claude -p`) are not archived by default, and of each skipped one only a record without text is kept (host, session id, file size and modification time, the cutoff setting it was decided under and the time it was written), unless you set `[transcripts] automated = "keep"` by hand, which archives them like the others; the redaction finds only the shapes it lists, so a secret in another form is stored as written; and a vector (384 numbers) for each chunk, made on this machine from the chunk's text by the local embedding model (or by your remote embedding provider if you opted in, see section 4 below), so that it can be searched by meaning. A vector derives from the text, lives in the same file and is deleted with it | Let a later session look back at what was said and search it. Kept locally, in the main database (which keeps its existing file permissions, so on Linux and macOS other local users may be able to read it) or in the file `transcripts.db_path` names (on Linux and macOS created readable only by you; on Windows it follows your user profile's permissions), and never synced by total-recall's own sync (Cortex and git). An archive in a folder that another service shares (Dropbox, iCloud, OneDrive) is copied by that service. What is kept, what is redacted and what is not: [Transcript archive](docs/transcripts.md) |
| Current-session markers (only while the transcript archive is on, Claude Code and pi on Linux and macOS): a small file `<data directory>/live/claude-code-<pid>.json` per Claude Code process, written by the plugin's `hooks/live-marker/run.sh` hook on session start and on each prompt, and `<data directory>/live/pi-<pid>.json` per pi process, written by the pi extension at session start and on each turn of your own session (never for a subagent child), each holding a session id, the path of that session's transcript file, its working directory and a time | Let the engine find the session that is running, so that a transcript tool can bring its newest text into the archive and default to its project. Local only: the directory is created readable only by you (0700, files 0600) on Linux and macOS, the files are never synced and never read by a tool as text, and neither the hook nor the extension sends anything anywhere. The next session start deletes the markers of processes that no longer exist and those over 30 days old. Nothing is written while the archive is off. See [Transcript archive](docs/transcripts.md#keeping-the-current-session-up-to-date) |

You control where the database lives by setting `TOTAL_RECALL_DB_PATH`.

---

## What data leaves your machine

### 1. Binary download on first launch (conditional)

If you use a git-sourced plugin install (Claude Code's `/plugin` flow, or the Copilot CLI, Codex CLI or Cursor plugin install), the plugin tree carries no engine binary and the `bin/start.js` shim downloads a prebuilt binary archive (about 100 MB) from **GitHub Releases** (`github.com/strvmarv/total-recall`) on first launch and verifies it by sha256 against the release `provisioning.manifest.json` before use. This is a one-time fetch of a compiled executable — no memory data is sent. The download URL is derived from the version in `package.json` and hits only `github.com` and `objects.githubusercontent.com`. No new data leaves the machine during this process.

This does **not** happen when installing via `npm install -g @strvmarv/total-recall` — all platform binaries ship inside the npm tarball.

### 2. ONNX embedding model (no runtime download)

The embedding model (`bge-small-en-v1.5`, ~133 MB) is fetched and sha256-verified at release **build** time and ships bundled inside the release/npm artifact in the `models/` directory. The runtime does **not** download it from HuggingFace or anywhere else — if the bundled model is missing, the binary fails fast with a clear error rather than reaching out to the network.

### 3. Web UI (local only)

`total-recall ui` binds a local loopback port (default 5577) and serves the management SPA with an ephemeral per-launch bearer token embedded in the page. No new data leaves the machine: the UI dispatches to the same local tool handlers as the MCP server, and the pricing table used to estimate costs in the Usage section is bundled local config — cost figures are estimates, not billed amounts.

### 4. Configurations you opt in to

Four optional configurations send data off your machine, to a system you choose and configure:

- **A Postgres backend** (`[storage] connection_string`): memories and knowledge are stored in that database instead of the local SQLite file.
- **Cortex** (`[storage] mode = "cortex"`): memories and the knowledge base entries you ingest (including the project docs ingested at session start) are synced to the Cortex instance you configure, telemetry (usage, skill usage, retrieval events, the compaction log) is pushed to it, team knowledge base queries go to it, and your skills are uploaded only when `[skills] auto_import` is on.
- **Git sync** (`[storage] mode = "git"`, set up with `total-recall sync init` or `sync join`, run by hand with `sync now`, and by the MCP server in the background and at session start and end): your memories and pins, and this machine's name in the commit messages, are pushed to the git repository you choose, and other machines' memories are pulled from it. Your memories and pins are sent when you run `sync now`, and in git mode the MCP server also syncs in the background every `[git_sync] interval_seconds` (default 300; 0 turns the background sync off; the first run comes one interval after the server starts, or after a running server picks up a change that turns sync on, within about 10 seconds), so they are pushed and pulled without a command. The server also syncs at session start and end: a pull at `session_start`, followed when it succeeds by a full cycle that pushes, and a full cycle that pushes at `session_end`. `interval_seconds = 0` does not stop these; to stop them, set `session_start = "off"` and `session_end = false`. On Claude Code, the [panel](docs/panel.md#starting-joining-and-leaving)'s `Join` and `Start new` run `sync join` or `sync init` and, when that works, `sync now` at once (unless the conversation was cleared or resumed meanwhile), so your memories and pins are pushed and pulled right away, also with `interval_seconds = 0`; its `Sync` and `Sync now` buttons run `sync now` too. The [Paseo plugin](paseo/README.md)'s `Sync` tab runs `sync now` on a press of `Sync now`, and its answers change what the next sync sends. They are stored in the repository as unencrypted plain text, visible to anyone with access to it. For a GitHub remote, `sync init` and `sync join` also send an unauthenticated request to `api.github.com/repos/<owner>/<repo>`, and each `sync now` asks unless a private answer from the last 24 hours is remembered (the public-repository check: the owner and repository name only, no credentials; a "private" answer is remembered for 24 hours; the background sync asks once each time the server starts it anew, at server start or when the server picks up a change, and not at all while a recent private answer is remembered). `sync init` and `sync join` contact the repository; `init` pushes a first commit with a small `manifest.json` (a random repository id, the total-recall version and the creation time) and a `.gitattributes` file, but no memories. Unless you pass `--no-sync`, `sync init` (also with `--url`) and `sync join` then run one sync at once, which pushes and pulls your memories and pins. `sync init` without `--url` also runs your `gh`, which contacts GitHub as the signed-in account: it reads the account name, looks the repository up and, when there is none, creates a private one; for a repository that already exists it may read its refs, its `manifest.json` and the date of its last commit. `sync join <owner>/<name>` asks `gh` only for the git protocol you configured. `sync doctor` changes nothing and contacts the repository it checks: GitHub through your `gh` (the account name and git protocol, the repository, its refs and its `manifest.json`), the repository through `git ls-remote`, and GitHub's unauthenticated public-repository check (which neither reads nor records a remembered answer). total-recall does not read or store the `gh` token.
- **A remote embedder** (`[embedding] provider = "openai"` or `"bedrock"`): the text to embed is sent to that service. This includes what you do on the [Paseo plugin](paseo/README.md)'s `Memory` tab, which has no server running: the words you search for, the text you add or edit, and, when you press `Find duplicates`, the texts of the hot and warm memories it checks.

Separately, the opt-in transcript archive (off by default) is never sent to a remote embedding service unless you set `[transcripts] allow_remote_embedding = true` by hand while a remote provider is configured; archive text is otherwise embedded only by the local model, and with a remote provider configured and the setting off the archive is not embedded at all and is searched by words only (the search query is not sent either). With the opt-in, the text of each chunk and the search queries go to that provider, and so does one fixed probe sentence that is never archive text, sent before the first batch and again after a chunk fails on its own; the archive keeps only the 384-number vectors the provider returns and refuses any other length. See [Transcript archive](docs/transcripts.md#the-remote-embedding-rule).

See [Configuration](docs/configuration.md) and [Connecting to Cortex](docs/cortex.md).

### 5. Update check (on by default)

About once a day when it gets an answer (`updates.check_interval_hours`, default 24), and no sooner than an hour after a failed attempt, the MCP engine asks `api.github.com` for the newest total-recall release, so that it can tell you in a "newer release available" notice that one exists. It does this in the background, never while the server starts. It requests `/repos/strvmarv/total-recall/releases/latest`, or the ten newest releases when you run a prerelease.

The request is unauthenticated and carries only the header `User-Agent: total-recall/<version>` (the version you run) and an `Accept` header. No identifier, memory, configuration or usage data is sent. GitHub does see the IP address the request comes from, as it does for any HTTPS request. The answer (the newest version, a one-line summary and the times of the last check) is kept by default in `~/.total-recall/whats-new/` (the data directory can be relocated with `TOTAL_RECALL_HOME`) and used only for that notice.

To turn it off, set `updates.check = false` in `config.toml`, or set `TOTAL_RECALL_NO_UPDATE_CHECK=1` in the environment of the server (Cursor does not pass that variable to its plugin server, so use the setting there). `updates.notice = false` turns the notice, and with it the check, off too. See [Configuration](docs/configuration.md).

### 6. The panel's issues and pull requests lists (Claude Code only, on by default)

On Claude Code builds with mod support, the [panel](docs/panel.md)'s sidebar lists the open issues, and in a section of its own the open pull requests, of the repository you are working in. While the sidebar is the panel's choice and docked, the panel itself (not the engine) runs `git remote get-url origin` in your project for each list, and, about every 10 minutes for each list (a failed read waits as long), if the remote is on github.com, reads that list from GitHub: two reads in all, one for issues (`is:issue`) and one for pull requests (`is:pr`). Each names the repository (`owner/name`) and asks for its five most recently updated open issues or pull requests with their statuses.

The panel first runs `gh api graphql --hostname github.com` for each list. When `gh` is installed and signed in, the request is made **as you, public repositories included**, with the account that is active when you have more than one, so GitHub can attribute it to that account.

If that gives nothing usable (`gh` is missing or not signed in, or the query fails), the panel sends an unauthenticated request to `api.github.com/search/issues` instead, carrying only the headers `User-Agent: total-recall-panel` and `Accept`; GitHub sees your IP address as for any request. If GitHub answers that it cannot show the repository (a private one) or is limiting requests (HTTP 403, 404, 422 or 429), the panel runs `gh api --hostname github.com` for the same search, with the same `gh` login. A `GH_HOST` for another server changes none of this. Nothing else is sent: no memory, pin, task or usage data, and no text from a session. The answer is shown to you in the sidebar and never sent to the model; it is kept in the panel's session state in Claude Code, not in total-recall's database.

To turn the issues off, set the plugin's `issues` option to false, and to turn the pull requests off, set its `pullRequests` option to false (`claude plugin configure total-recall`; each list has its own option, and turning one off leaves the other). To turn both off, set `TOTAL_RECALL_NO_UPDATE_CHECK` or `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` to a value that is not empty, `0` or `false` in the environment Claude Code runs in. The `updates.check` setting in `config.toml` does not apply to either, because the engine does not make these requests. Nothing is read either while the panel is set to `line` or `off`, or while the sidebar cannot dock.

### 7. The Paseo plugin's Work tab (on by default)

The [Paseo plugin](paseo/README.md)'s `Work` tab lists the open pull requests and issues of the workspace's repository. Only while that tab is open in one of your Paseo apps, the plugin runs `git remote get-url origin` in the workspace's folder on the daemon's machine and, when the remote is on github.com, runs `gh api graphql --hostname github.com` there, at most about every 5 minutes, when you press `Refresh`, and when you switch `Mine`. The request names the repository (`owner/name`) and asks for its open pull requests and issues; with `Mine` it asks for those written by or assigned to `@me`. It is made **as you**, with the account `gh` has active. Without `gh`, or signed out, nothing is read: there is no unauthenticated request. Nothing else is sent: no memory, task or usage data, and no text from a session.

The answer is shown to you and is not written to disk. Turn the lists off in the plugin's settings (`List pull requests`, `List issues`); `TOTAL_RECALL_NO_UPDATE_CHECK` and `updates.check` do not apply to them. Pressing a card puts the number and address of that item, and its title if your prompt template asks for `{title}`, into Paseo's New workspace screen; nothing is sent to a model until you send it.

With Cortex, a `Knowledge` search on the plugin's `Memory` tab sends the query to your Cortex instance. The plugin sends nothing else itself. What its panel shows, memory and task text included, travels over Paseo's own connection from the daemon's machine to each device you use Paseo on.

### 8. Nothing else

By default there is no telemetry, no crash reporting, no usage analytics, no cloud sync and no account system, and apart from the first-launch download (item 1), the version check (item 5), on Claude Code, the panel's issues and pull requests lists (item 6) and, in the Paseo plugin, its `Work` tab (item 7), the plugin contacts nothing on its own.

---

## Embeddings and AI processing

By default, vector embeddings are computed **locally** using the bundled ONNX runtime and `bge-small-en-v1.5` model, and your text is not sent to an embedding API or any remote model service. That changes if you configure a remote embedder (above); with Cortex, synced content and knowledge base queries are processed by the Cortex instance.

---

## Data you ingest from other tools

On `session_start`, total-recall scans known memory locations for Claude Code, Copilot CLI, Cursor, Cline, OpenCode, and Hermes and imports entries it hasn't seen before. This import is local filesystem access only — the import itself makes no network call (with a Postgres or Cortex backend, imported entries are stored or synced like any other memory, and with a remote embedder their text is sent to it to be embedded). Imported entries are deduplicated via content hash in an `import_log` table.

---

## Data retention and deletion

All data is yours. Most memories age out automatically (decay moves unused entries to colder tiers over time), but entries you mark **sticky** (via `memory_pin`) are exempt from decay and compaction — they persist indefinitely until you explicitly unpin (`memory_unpin`) or delete them.

The opt-in transcript archive has no retention period by default (`retention_days = 0`): what the archive stored (text and vectors) stays until you delete it, and nothing the host deletes later, such as a session file Claude Code removes, is removed from the archive. Set `[transcripts] retention_days` to a number of days by hand in `config.toml` and each session start removes the archived sessions whose last activity is older than that (a session you keep using is kept whole) and skips older session files; `total-recall transcripts prune --older-than <age>` does the same once, after asking. A pruned session's older records are not archived again while its file exists. Deleted text is scrubbed from the archive file and its write-ahead log as `forget` does. See [Pruning and retention](docs/transcripts.md#pruning-and-retention).

To delete everything:

```bash
rm -rf ~/.total-recall/
```

To delete only memories while keeping config:

```bash
rm ~/.total-recall/total-recall.db
```

The opt-in transcript archive is deleted with `total-recall transcripts forget` (a session, a project or everything; see [Transcript archive](docs/transcripts.md)), which also removes the deleted text and its vectors from the file (and tells you when it could not) and keeps it from being archived again. `forget` cannot reach copies that another service made of a database or archive file in a folder it shares (Dropbox, iCloud, OneDrive). Deleting `total-recall.db` also deletes an archive that is kept in it (the default); an archive in its own file (`transcripts.db_path`) is a separate file to delete. The current-session markers are not part of the archive: they are small files under `<data directory>/live/` that session starts prune and that you can delete by hand at any time (the file `enabled` there is the archive's on-switch, so deleting it turns the tools off until the next engine start mirrors the setting again).

By default there is no remote copy to request deletion of. The commands above do not remove a copy in Postgres or Cortex; delete it in that system.

---

## Cross-device sync

By default total-recall does not provide cloud sync (Cortex and git sync, above, are the two opt-in exceptions). If you point `TOTAL_RECALL_DB_PATH` at a folder managed by a third-party sync service (Dropbox, iCloud Drive, OneDrive, etc.), that service's own privacy policy governs the data in transit and at rest on their infrastructure.

---

## Contact

Questions or concerns: open an issue at [github.com/strvmarv/total-recall/issues](https://github.com/strvmarv/total-recall/issues).
