# Claude Code panel: design notes

Reference detail for the parts of `2026-12-12-claude-code-panel-design.md`. Each part's own spec draws from it.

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
| `knowledge` | `collections`, `chunks` | count queries, never loading chunk rows; a collection is what `status` counts as one (metadata type `collection`) |
| `tokens` | `today`, `week`, `month`, each `{in, out}` | usage tables. All hosts, as `total-recall usage` reports them (Copilot CLI records output only). `today` starts at local midnight; `week` and `month` are the last 7 and 30 days. `in` is input plus cache writes plus cache reads |
| `update` | newer version or `null` | the update checker's saved `latest-<channel>.json` against the running version. `null` when `updates.notice` or `updates.check` is off, when `TOTAL_RECALL_NO_UPDATE_CHECK` switches the check off, or for a dev build. No network request, and nothing is marked as seen |
| `reembed` | whether the stored embedder fingerprint differs from the configured one | the existing read-only stamp reader |
| `sync` | `null` when the mode is not `git` or this machine has not joined a sync repository (the identity check `sync status` uses; `GitSyncStatusReader` does not report it); else last success, whether there is a last error, and the open review and blocked counts | `GitSyncStatusReader` |

In `postgres` mode `memory`, `pins`, `knowledge` and `tokens` are `null`: the command does not connect to a server.

Without `--json` it prints a short plain-text summary.

## Engine: correct the Claude Code usage import

Token usage is only worth showing if it is right. Today `ClaudeCodeUsageImporter` records one event per transcript line, and Claude Code writes several lines for one assistant message, each repeating the same `usage`. In one project's transcripts that counted 10.4M tokens for 4.0M. It also reads only top-level transcript files, so subagent usage is missing.

- One event per message (the message id), however many lines carry it.
- Subagent transcripts (`<session>/subagents/*.jsonl`) are imported and counted under their parent session.
- **A second fault to fix with it:** the daily rollup cuts off mid-day and writes each day with `INSERT OR REPLACE` (`UsageDailyRollup.cs`), so a later run replaces a day's total with only the rows that expired since. The rollup cuts off on a UTC day boundary and adds the expiring rows to the day's existing total. This also covers the half-rolled day an existing database already has.
- A one-time repair runs with the next usage import, over every transcript still on disk. First, the row kept for each stored message is given the message key (stored rows are keyed by line), and the rows a transcript proves to be extra copies are removed. Only then is anything inserted: the subagent usage that was never read.
- Neither the repair nor the import adds an event for a host from a day that already has a rolled-up total for that host.
- Only usage never counted before is queued for Cortex: never a message already stored or rolled up.

Three things stay as they are: rows whose transcript is gone, daily totals already rolled up, and usage already pushed to Cortex.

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

The sidebar is used only in the fullscreen layout. It opens by itself from 144 columns and from 110 when the person asks. Otherwise (narrower, or not fullscreen, as under tmux by default) the line bar shows instead and a press that cannot dock says so. The mod checks layout and width itself before it opens the pane, because the engine would place it above the prompt on the main screen. Closing the pane with its own close control selects `line`.

A first-time card (mockup D) replaces the body the first time the pane docks, once ever.

Status line: `● ready · <storage>` with `checked <ago>`; `<storage>` is the `session_start` result's text when the mod has seen one, so a fallback does not read as the configured mode. Other states: `engine not installed yet`, `status unavailable`. Without a status, the session counters and tasks still show.

A section with nothing readable is left out. SYNC shows only when `sync` is not null: the mode is `git` and this machine has joined a sync repository. NEEDS ATTENTION and TASKS show only when they have rows.

### Needs attention

| Row | When | Button |
|---|---|---|
| `storage fell back to sqlite` | session start reported a failed backend | none |
| `embeddings out of date` | `reembed` is true | none |
| `retrieval quality dropped` | `regressionAlerts` is not empty | none |
| `startup self-test failed` | `smokeTest.passed` is false | none |
| `<n> sync items to review` | open review items are over 0 | Review |
| `<n> memories held back from sync` | blocked entries are over 0 | none |
| `sync failing for <n> days` | there is a last error and the last success is over a day old | none |
| `sync has never succeeded` | there is a last error and no success yet | none |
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
| Update | runs `/total-recall:commands update`. Whether submitting it as a prompt runs the command is checked live; if not, the mod runs it with `$.command.run` |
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

The parts and their order are in the parent design. Each merges to `main` with the mod switched off: `hooks/hooks.json` does not list it until the last part, so no install loads a half-built panel. Until then, tests and live checks load the mod from a temporary copy that adds the `modules` entry. User documentation for the panel is written by the last part.

## Deviation: the issues list (#235)

The ISSUES section reads GitHub, which the engine must not do under the rules above, so the mod does it itself. It departs from this document in three ways, none of which touches the engine:

- **A second source of values.** "One read-only source" held for the engine's values; the issues come from the mod's own request to `api.github.com/search/issues` (and `gh api` for a repository the search cannot see), kept in `$.state` under `issues` and keyed by the session's directory, never in the database.
- **Programs run on the project's behalf.** `git remote get-url origin` and `gh` are the first programs found on PATH that the mod runs beyond `node` (for `hooks/engine-path.js`) and the provisioned engine. They follow the rule `findEngine` already applies: run by argument vector with the plugin's directory as the working directory, so a program in the project's own is never found.
- **The first routine network request the panel makes.** It is on by default, with its own `issues` option and the two environment switches the version check also honours (`TOTAL_RECALL_NO_UPDATE_CHECK`, and Claude Code's `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC`); the config setting `updates.check` is out of the mod's reach. It runs only while the sidebar is the choice and docked, at most every ten minutes, so the "never in the way" and "unknown is not zero" rules hold: no hook waits for it, and a read that gives nothing leaves the section out.

## Deviation: the pull requests list (#238)

The PRS section is the issues list's deviation again, for a second list, and adds nothing new in kind:

- **One pipeline, two kinds.** The same code reads both lists, parameterized by kind (`issue` or `pull`: the search term, the item filter, the address of a link and of the closing link, and the draft marker); each kind has its own value in `$.state` (`issues`, `pulls`), its own module copy, its own in-flight flag, its own ten-minute clock and its own `userConfig` option (`issues`, `pullRequests`). A list draws only the addresses of its own kind, so a value of the wrong kind in state draws nothing.
- **A second request.** Each list makes its own search and its own `git remote get-url origin`, so a read of one never waits for the other: the two are started without either awaiting the other, each with its own time limit. The two environment switches turn both off, and the config setting `updates.check` is still out of the mod's reach.
- **What it does not read.** A search answer carries no CI status and no review decision; asking for them would take a request per pull request, so they are not shown.

## Deviation: the sidebar trimmed (#241)

The approved design drew a section for the pins, the knowledge base, token usage and git sync, and a button inside the section it belonged to. The person who runs the panel asked for a shorter sidebar, so:

- **Four sections go.** PINS, KNOWLEDGE, TOKENS USED and SYNC are not drawn. The pins count is the note of the MEMORY heading (a MEMORY section is drawn for either the counts or the pins count), and the git sync state is a clause of the status line, by a fixed ladder: a run of the panel's (`syncing…`), else a failed last try, else no success yet, else the age of the last success. While the last try has failed the age is not shown; NEEDS ATTENTION already says how many days from a day on. The engine's `panel status` still reports knowledge and tokens; the panel stops keeping them, so a status stored earlier that holds them is accepted and ignored.
- **One bar for the buttons.** `Bar`, `Compact`, `Hide`, `Review` and `Sync` are drawn in the top bar, in the alphabetical order of their labels, those that apply only (`Bar` and `Hide` always), as a wrapping row with a one-column gap and a box for each button that does not shrink; `Clear` stays under TASKS, next to the list it empties. `Sync now` is `Sync`. A button leaves the bar and returns as its condition changes, so the others change position.
- **The sync section went with the bar, not before it.** The change was built in cycles; the sync clause came first and the SYNC section left only with the bar that took its button, so the Sync button was never without a place between two commits.
- **Unchanged.** The one-line bar, the first-time card, NEEDS ATTENTION and what each button does.

## Deviation: the tokens used came back as rows

Right after the trim, the person who runs the panel asked for token usage back. The 36-line ceiling of the trim left 3 lines, so it did not return as a section (a heading and a counted-age line would have taken 5): the MEMORY section ends with three rows, `today`, `7 days` and `30 days`, each `<label padded to 8><in> in · <out> out`, with no heading and no age. The figures and their windows are those of the engine's `panel status` `tokens`, whole or not at all; the section is drawn for the counts, the pins count or the tokens, any of the three.

## Left to the builder

The JSON field names, the module split inside `hooks/panel/`, the exact wording of fixed prompts, toasts and the plain-text summary, number formatting, and timeouts.
