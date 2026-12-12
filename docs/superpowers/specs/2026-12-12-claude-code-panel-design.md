# Claude Code panel

A Claude Code mod that ships in the total-recall plugin: a docked sidebar, a one-line bar, and `/total-recall-panel`.

Mockup (approved): `../mockups/2026-12-12-claude-code-panel.md`. It is the reference for what each state contains and in what order. This document says where the data comes from and how things behave.

## Intent

total-recall does its work out of sight. The panel shows it working during a session, shows what it costs (pin tokens, token usage), and puts problems in front of the person who would otherwise only learn of them by asking.

## Goals

- Session activity, memory and knowledge counts, pin cost, token usage, problems needing attention, git sync and the session's tasks, visible without asking.
- The person chooses sidebar, line or off, and the choice persists.
- Opening, drawing and refreshing the panel never blocks a prompt, a tool call or startup.

## Non-goals

- The transcript archive: no section and no status for it.
- Pin text, unpin, insights, retrieval hit rate, and a web UI button.
- Hosts other than Claude Code. Their manifests and hooks do not change.
- A count of pin injections.
- Live token usage. The numbers are as of the engine's last usage import.

## Anti-goals

- A panel that writes to the database, runs a migration or downloads the engine by being visible.
- A number shown as 0 because it could not be read.
- A panel that adds text to the model's context. Nothing goes to the model except the fixed prompt of a button the person pressed.

## Constraints

- The engine is .NET NativeAOT: the new command must use no reflection-based JSON.
- Only an already provisioned engine from this plugin is run, found the way `hooks/engine-path.js` finds it. Never `bin/start.js` (it provisions), never a `total-recall` on PATH.
- A mod has no Node APIs and imports only `claude-code` and files of the plugin.
- Node tests run on Node 20 with no dependencies.
- `hooks/hooks.json` keeps its existing hooks unchanged.
- Claude Code builds without mod support must still load the plugin's hooks and MCP server without an error. This is checked on such a build before the merge to `main`.

## Approaches

1. **A read-only engine command that the mod runs (chosen).** `total-recall panel status --json` returns everything the panel draws in one call. It works when the MCP server is down, it is testable in C#, and it cannot migrate or write. It costs one short process per refresh, and it cannot see state held only in the server process.
2. **The mod calls the running server's MCP tools.** No new process, and live in-process state (re-embed progress, storage fallback). But the `status` tool reads every knowledge chunk on each call, several values (pin cost, usage since midnight) do not exist in any tool, and the panel goes blank when the server is not connected.
3. **The engine writes a snapshot file that the mod reads.** Cheap to read, but stale between writes, and it adds a writer to the server.

Approach 1 wins because the panel polls, so the read must be cheap and must not depend on the server. The few facts only the server has are taken from the `session_start` result the mod sees pass by.

## Engine: `total-recall panel status --json [--project-dir <dir>]`

Read-only. It opens the database the way `GitSync/ReadOnlyDatabase.cs` does: no migration, no pragma, no file created. It exits 0 and prints one line of JSON. Each value it cannot read is `null`; one failing part never drops the others. No database file, a pending write-ahead log, or a missing table give `null` parts, not an error.

| Part | Content | Source |
|---|---|---|
| `storage` | configured mode: `sqlite`, `git`, `cortex`, `postgres` | config |
| `memory` | `hot` (without pinned), `warm`, `cold` memory counts | count queries |
| `pins` | `count`, `tokens` | the pinned block as `PinnedBlockRenderer` renders it for the project of `--project-dir`, estimated with the engine's existing token heuristic |
| `knowledge` | `collections`, `chunks` | count queries, never loading chunk rows |
| `tokens` | `today`, `week`, `month`, each `{in, out}` | usage tables. `today` starts at local midnight; `week` and `month` are the last 7 and 30 days. `in` is input plus cache writes plus cache reads |
| `update` | newer version or `null` | the update checker's saved `latest-<channel>.json` against the running version. `null` when `updates.notice` or `updates.check` is off, or for a dev build. No network request, and nothing is marked as seen |
| `reembed` | whether the stored embedder fingerprint differs from the configured one | the existing read-only stamp reader |
| `sync` | `null` unless the mode is `git`; else last success, whether there is a last error, and the open review and blocked counts | `GitSyncStatusReader` |

In `postgres` mode `memory`, `pins`, `knowledge` and `tokens` are `null`: the command does not connect to a server.

Without `--json` it prints a short plain-text summary.

## Engine: correct the Claude Code usage import

Token usage is only worth showing if it is right. Today `ClaudeCodeUsageImporter` records one event per transcript line, and Claude Code writes several lines for one assistant message, each repeating the same `usage`. In one project's transcripts that counted 10.4M tokens for 4.0M. It also reads only top-level transcript files, so subagent usage is missing.

- One event per message (the message id), however many lines carry it.
- Subagent transcripts (`<session>/subagents/*.jsonl`) are imported and counted under their parent session.
- A one-time repair runs with the next usage import, over every transcript still on disk: it removes the stored rows that a transcript proves to be extra copies of a message already counted, and imports the subagent usage that was never read.
- A row whose transcript is gone stays as it is. Daily totals already rolled up stay as they are. Usage already pushed to Cortex is not recalled.

The fix applies to every reader of the usage tables (`total-recall usage`, `usage_status`), not only the panel. Other hosts' importers are not changed.

## Mod

Files: `hooks/panel/` (`register.tsx`, and the logic in plain `.js` so Node tests can load it), `types/index.d.ts`, `"modules"` in `hooks/hooks.json`, `"types"` in `.claude-plugin/plugin.json`, and `types/` in the `files` list of `package.json`.

### Where values come from

- **Engine status:** refreshed at session start, on each prompt and at the end of each turn; at most once a minute, or after ten seconds following a failure. Never awaited by a hook. None in a non-interactive session.
- **Session counters:** successful calls of this session, under both the plugin and the standalone server prefixes. `searches` counts `memory_search` and `kb_search`; `stored` counts `memory_store`; `used` counts `memory_feedback` unless its `used` argument is false.
- **From the `session_start` result:** storage fallback (the `storage` text says a backend failed), retrieval regression (`regressionAlerts`), self-test failure (`smokeTest.passed` is false). If the mod saw no `session_start` result, these three are not shown.
- **Tasks:** folded from the successful `TaskCreate`, `TaskUpdate` and `TodoWrite` calls of the main loop. Subagent calls are ignored. `Clear` empties the panel's view only.

### Sidebar

A 34-column pane titled `total-recall`. `Bar`, `Hide` and the status line stay put; the sections below scroll, so height is not a limit. Order: NEEDS ATTENTION, THIS SESSION, MEMORY, PINS, KNOWLEDGE, TOKENS USED, SYNC, TASKS.

It opens by itself from 144 columns in a fullscreen terminal and from 110 when the person asks. Below that, the line bar shows instead and a press that cannot dock says so. Closing the pane with its own close control selects `line`.

A first-time card (mockup D) replaces the body the first time the pane docks, once ever.

Status line: `● ready · <storage>` with `checked <ago>`. Other states: `engine not installed yet`, `status unavailable`. Without a status, the session counters and tasks still show.

A section with nothing readable is left out. SYNC shows only when `sync` is not null. NEEDS ATTENTION and TASKS show only when they have rows.

### Needs attention

| Row | When | Button |
|---|---|---|
| `storage fell back to sqlite` | session start reported a failed backend | none |
| `embeddings out of date` | `reembed` is true | none |
| `retrieval quality dropped` | `regressionAlerts` is not empty | none |
| `startup self-test failed` | `smokeTest.passed` is false | none |
| `<n> sync items to review` | open review items are over 0 | Review |
| `<n> memories held back from sync` | blocked entries are over 0 | none |
| `sync failing for <n> days` | there is a last error and the last success is over a day old, or there was never one | none |
| `<version> is available` | `update` is not null | Update |

The embeddings row says only what is known from the database. A difference can mean a re-embed is running, waiting for a server, failed, or turned off (`on_model_change` `warn` or `block`), so the row does not claim one is in progress.

Blocked entries have no button: `sync status` lists them, and releasing one (`sync unblock`) can release a detected secret, so the person does it deliberately.

### Line bar

One line above the prompt, as in mockup E. It reads `● total-recall`, then pins and their tokens, searches, stored and the tasks chip. When anything needs attention, `! <n> need attention` takes the place of the pin part. Its buttons are `Sidebar` (only while the choice is `line`) and `Hide`. The end of the text is cut first in a narrow terminal.

### Buttons

| Button | Does |
|---|---|
| Compact | submits a fixed prompt asking for hot-tier compaction. Drawn only when the hot count is over 0 |
| Review | submits a fixed prompt asking the model to list the sync review items with the plugin's own CLI and to answer none without the person's say-so |
| Update | submits the fixed prompt `/total-recall:commands update` |
| Sync now | runs the engine's `sync now` in the background; a toast says it started and another how it ended |
| Clear | empties the task view |
| Bar, Hide, Sidebar, Got it | change the choice or close the card |

No fixed prompt carries text that came from memory, a sync repository or a release.

### Command

`/total-recall-panel sidebar | line | off | status`. The first three set the choice; `status` prints the engine's plain-text summary; anything else prints the usage line. The answer is shown to the person and not sent to the model.

The choice is kept in the mod's own store (`$.store`), default `sidebar`. It works before the engine is installed, and needs no engine command that writes.

### Failures

Every hook catches its own errors, logs one line with the error's name only, and blocks and rewrites nothing. A missing engine, a non-zero exit, a timeout or unreadable JSON give the states above and never a toast on a background refresh.

## Testing

- C#: the usage import counts a multi-line message once and reads subagent files; the repair removes only proven copies, keeps rows with no transcript, and does nothing when run again.
- C#: `panel status` over seeded, empty, missing and write-ahead-log-pending databases; it leaves the database files byte-identical and creates none.
- Node (`test:shim`): the pure logic (parsing, the due rule, counters, task folding, which rows and sections each state has).
- `claude plugin validate` and `claude plugin test` for the hooks and drawn trees. CI has no Claude Code, so these run locally and their result goes in the PR.
- A live check in a real terminal for each slice that draws something. A published release engine lacks the new command, so live checks use a locally published engine placed in the plugin's `binaries/<rid>/`.

## Delivery

No release until the person is satisfied with the whole panel. The marketplace installs from `main`, so the work collects on `feat/claude-code-panel`, each slice as its own PR into that branch, with no version bump in between. When the person is satisfied, the branch merges to `main` once and that release is cut right away by the normal release flow: without it, a new install would get the panel with an engine that lacks `panel status`. An engine that lacks the command shows `status unavailable`.

1. `panel status`, the line bar and the command.
2. The sidebar: session, memory, pins, knowledge, tasks, the first-time card.
3. The usage import fix and repair.
4. Token usage.
5. Needs attention.
6. Git sync: the SYNC section, `Sync now`, `Review` and the two sync attention rows.

User documentation goes with the slice that adds the behaviour.

## Left to the builder

The JSON field names, the module split inside `hooks/panel/`, the exact wording of fixed prompts, toasts and the plain-text summary, number formatting, and timeouts.
