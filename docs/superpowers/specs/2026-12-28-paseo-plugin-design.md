# A total-recall panel for Paseo

## Intent

Someone who works in Paseo has total-recall running in their agents and no way to see it. The panel exists only in
Claude Code's own terminal and desktop app. This brings it to Paseo as a plugin other total-recall users can install,
and it works for any agent Paseo runs whose tool calls name total-recall, not only Claude.

## Goals

- One docked tab that shows what the focused agent has searched and stored, and the state of the memory store.
- Works in Paseo on desktop, in a browser and on a phone.
- A small package. It uses the total-recall already installed and never downloads or bundles an engine.
- The panel rules (counting, wording of conditions, reading tool answers) stay in one place for both panels.

## Non-goals

- Connecting agents to total-recall. The plugin shows it; each harness's own setup still provides it.
- What Paseo already shows: agents, subagents, tasks, context use, pull requests. Also the line bar, docking rules and
  first-time card, which exist because of Claude Code's layout.
- The repository's issue and pull request lists.
- Any change to the Claude Code panel's behaviour.

## Anti-goals

- Showing a different database from the one the agents use without saying which one is shown.
- A count or list that looks complete when it is not.
- Looking at the panel changing the database: no migration, re-embedding, sync or new file.
- Memory text reaching people who only have collaborator access to the Paseo host.

## Approaches

1. **A native Paseo plugin in its own small package, source in this repository (chosen).** Real tab, works on phones,
   reuses the pure logic. Costs a second drawing layer and a second published package.
2. Show the existing web UI (`total-recall ui`) inside Paseo. Least code, but it knows nothing of the running agent,
   listens on a port, and a phone cannot reach the daemon machine's localhost.
3. Ship the plugin inside the main npm package. One release, but every install would fetch about 378 MB, mostly
   engines and model, for a small UI.

## Parts

Each part is its own pull request. Part 1 is designed here; each later part gets a short design first.

| Part | Content |
|---|---|
| 1 | Read-only `Overview` and `Memory`, installed from a local folder, with two read-only engine commands |
| 2 | `Search`, and `Pin`, `Unpin`, `Forget` |
| 3 | `Stats` |
| 4 | `Sync`: state, sync now, answering what waits. Joining, leaving and archive upkeep only if asked for |
| 5 | Publishing: npm, the Paseo registry, user docs, `PRIVACY.md` |

Publishing is on hold and comes last (decided 2026-12-28). Until then the plugin is installed from a local folder or
this repository, its `package.json` is `private`, and nothing in the release workflow changes.

## What was checked

Observed on 2026-12-28 with Paseo 0.22.4 and total-recall 4.29.1 on Linux, unless marked:

- A Claude agent's timeline holds each total-recall call as a `tool_call` item with `mcp: {server, tool}`, `status`,
  `detail.input`, and the tool's whole JSON answer as an object in `detail.output.output`.
- Paseo cuts long strings in an item (about 64K units per tool call, read in its source) and keeps the structure.
- `panel status --json --project-dir <dir>` works outside Claude Code.
- A second `serve` beside a session's own answered its first call in 0.4 s, `memory_list` and `panel_search` without
  `session_start`, and exited when its input closed. It used about 220 MB after a search had loaded the model.
- `serve` is not read-only: opening the store can migrate it or start a re-embed (`ServerComposition.cs`).
- Paseo's plugin compiler accepts `logic.js` and `now-logic.js` unchanged under `shared/`. It refuses imports from
  outside the plugin's `client/`, `server/` and `shared/`.
- Paseo's online docs describe `timeline.pages()`; the client in 0.22.4 has only `timeline.refetch()`.
- The finished plugin, installed from the folder: `running`; a Claude agent's history was folded in 54 ms and a live
  `memory_search` was counted within a second. `panel pins` and `panel show`, from an engine built from this branch,
  answered through the plugin's own code, and the database, `-wal` and `-shm` files were the same before and after.
  An install folder pointing nowhere and an engine without the two commands (4.29.1) gave the answers designed for them.
- The compiled client bundle, drawn in a headless browser with `react-native-web` and stand-ins for Paseo's hooks: both
  views, narrow, wide and compact, light and dark, every notice, one row open at a time, and quick switching between two
  agents (one subscription left, no figures carried over). The bundle holds no `\p{...}`.
- **Not checked:** the panel inside a real Paseo app, a phone, the Command Center item, what `/clear` does to a Paseo
  timeline, macOS and Windows. No provider but Claude was available on the machine, so how Codex, Copilot, pi and other
  agents label MCP calls is still unknown.

## Part 1

### What the person sees

A workspace panel, `total-recall`, allowed in the Explorer and the main area. It follows the focused agent: when the
focused tab is an agent's chat it shows that agent, and it keeps the last one while a file or terminal has focus. When
it opens with no chat focused, as on a phone, it takes the workspace's most recently active agent. The agent's title is
at the top. With no agent at all it shows the store alone. A Command Center item, `Open total-recall panel`, opens it in
the Explorer. It never opens itself.

```text
┌ total-recall ─────────────────┐   ┌ total-recall ─────────────────┐
│ Fix the login redirect        │   │ Fix the login redirect        │
│ [Overview]  Memory            │   │  Overview  [Memory]           │
│ ● ready · git · synced 12m    │   │ RECALLED BY THIS AGENT        │
│                               │   │  Panel version footer design  │
│ NEEDS ATTENTION             1 │   │  The panel (Claude Code)      │
│  ! 2 sync items to review     │   │ STORED BY THIS AGENT          │
│ THIS AGENT                    │   │  nothing yet                  │
│  searches 3  used 1  stored 0 │   │ PINNED                      5 │
│ MEMORY                 5 pins │   │ ▾ Open a git worktree before… │
│  0 hot · 761 warm · 0 cold    │   │    Open a git worktree before │
│  tokens today  101k in · 302… │   │    making any edits to a      │
│                               │   │    repository.                │
│ ~/.total-recall               │   │  Never use commit trailers…   │
│ engine 4.32.0                 │   │                               │
└───────────────────────────────┘   └───────────────────────────────┘
```

- `NEEDS ATTENTION` is absent when there is nothing. A value that could not be read is left out, never shown as 0.
- Rows in `Memory` open to the whole text. Long text scrolls; nothing is editable in this part.
- The foot of `Overview` names the data folder and engine version in use, so a wrong store is visible.
- Layout, spacing and colours are Paseo's (`theme`, `layout.compact`), not a copy of the terminal look.

### Shape

```text
paseo/
  paseo-plugin.json  package.json  tsconfig.json  README.md
  index.client.tsx   index.server.ts
  client/            the panel and its two views, React Native only
  server/            engine lookup, command runner, session watcher
  shared/            contracts; shared/panel/ = copies of the logic files
```

The daemon side does all reading and folding. The client only draws, so a phone never loads an agent's history.

| Contract | Kind | Gives |
|---|---|---|
| `session.watch` `{agentId}` | subscription | counts, recalled and stored rows, what `session_start` said, and the time history was read back to, if cut |
| `store.status` `{agentId or null}` | RPC | engine state, engine version, data folder, parsed `panel status` |
| `memory.pins` | RPC | the pinned rows |
| `memory.get` `{id}` | RPC | one memory or knowledge entry, whole |

All four leave `permissions` unset, which Paseo treats as owner-only. A collaborator sees one line saying the panel is
for the host's owner.

### This agent

- `session.watch` subscribes to the agent's timeline first and holds what arrives, then reads history, then takes up what
  it held. Each call is counted once, by its `callId`, when it reaches a final status, so the overlap does no harm.
- History is read back at most 2,000 entries. If there is more, the section says `since <time>`, and what `session_start` reported
  may be missing.
- After a replacement, a rewind or a reconnect it starts again from history rather than patching.
- A call belongs to total-recall when `mcp.server`, with `-` read as `_`, is `total_recall` or ends in `_total_recall`.
  Without `mcp`, the names in `TOOL_PREFIXES` count. It is then given the name `mcp__total-recall__<tool>` and passed
  to the existing `countAfter`, `recordCall` and `sessionServer`, with the answer as text.
- The figures cover the conversation Paseo shows for the agent, which is why the headings say `THIS AGENT`. The Claude
  Code panel starts again at `/clear`; this one does so only if Paseo's timeline does.
- An answer in a shape we cannot read still counts, but adds no row.
- Only the agent's own calls count. A provider's subagents have separate timelines and are left out; the Claude Code
  panel includes them, so the two can differ.

### Finding the engine

The `Install folder` setting, when set, and nothing else. Otherwise the newest usable engine of these, so that an old
copy does not hide a new one:

1. The package behind `total-recall` on the daemon's `PATH`, links followed.
2. The install path Claude Code records in `~/.claude/plugins/installed_plugins.json`.

"Usable" is the check `resolveEngine` in `pi/floor.js` makes: supported platform, binary present, model files intact.
The plugin runs that binary directly and never `bin/start.js`, which would download a missing engine. If none is usable
the panel says so and links to the install page. The lookup is repeated when the panel opens and after a failed run.

An engine without the two new commands answers them with exit code 2. The panel then says `total-recall <version> is
too old to list memories; update it`, and `Overview` still works. No minimum version is written down anywhere.

### Which store

The engine gets the daemon's environment. A `Data folder` setting, when set, is passed as `TOTAL_RECALL_HOME`. An agent
started with a different `TOTAL_RECALL_HOME` or `TOTAL_RECALL_DB_PATH` cannot be detected; the foot of `Overview` is how
a person notices. With `TOTAL_RECALL_DB_PATH` in the environment the foot names that file instead of the folder.

### Reading the store

- `store.status` runs `panel status --json --project-dir <agent's directory>`, with a 15 s limit. Results are shared per
  directory. It runs when the panel opens, when the agent's turn ends (at most once a minute), and every five minutes
  while the panel is mounted.
- `memory.pins` runs a new `panel pins --json` (every pinned memory, whatever its project, at most 200, as previews),
  and `memory.get` a new `panel show <id> --json` (one local memory or knowledge entry, whole). Both follow the rules
  of the other `panel` commands: they open the database read-only, write, create and migrate nothing, take no lock, use
  no network, load no model, and exit 0 with `null` for what could not be read. In `postgres` mode both answer `null`
  and the panel says the list is not available for that storage.
- An entry held only by a remote knowledge base cannot be opened; its row says so.
- The plugin starts no `serve` in this part, so it never imports, sweeps, syncs, migrates or re-embeds.
- Each has a 15 s limit. A failure shows `could not read the memories` with a retry and leaves the last good list.
- The status line names the storage the agent's `session_start` reported, else the one `panel status` reports.
  `NEEDS ATTENTION` takes fallback, retrieval and self-test from the agent, everything else from `panel status`. When
  the agent runs on a fallback store the pinned list is hidden, as in the Claude Code panel.
- The Claude Code panel's `no sync for <n> days` row needs a watch over many minutes and is left to Part 4. The status
  line's `synced 3d` already shows the age.
- Memory text is never written to the plugin's logs. Failures log the command or tool name only.

### Keeping the logic in step

`hooks/panel/*-logic.js` stays the source. `scripts/sync-paseo-logic.js` writes the files the plugin uses to
`paseo/shared/panel/`, with a "generated, do not edit" line, and `--check` fails when they differ. The check runs in
`test:shim`. Where a function's wording is about Claude Code (`update it in /plugin`), the plugin supplies its own; the
shared files are not changed to suit Paseo.

The engine lookup is a small copy of the rule in `pi/floor.js`, covered by tests that run both over the same
cases.

### Tests

Modules under test are plain `.js` with type comments, because CI's Node 20 cannot import TypeScript.

- .NET tests for the two commands, including that an old-schema or missing database is left as it was.
- Node tests in `test:shim`, with no npm install: folding a recorded timeline (counts, rows, failed calls, cut answers,
  replacement, rewind, history overlapping live events), engine lookup, the drift check.
- A CI job that installs `paseo/`'s dev dependencies and runs its typecheck.
- By hand, recorded in the pull request: install from the folder; desktop, a compact window, dark theme and a phone; no
  engine; an old engine; a Claude agent; and one other harness, whose tool labels are then written into this document.

### Done when

- With a Claude agent focused, a `memory_search` in the chat raises `searches` and lists its results without a refresh.
- Focusing another agent switches the session figures; focusing a file does not.
- Counts are the same after closing and reopening the panel.
- With no total-recall installed the panel explains that, and nothing is downloaded.
- `paseo plugin ls` shows it `running`, and the database file is unchanged after using the panel with no agent running.

## Later parts: decisions already made

- **Writes (Part 2)** follow the Claude Code panel's rules: only on an open row whose whole text is shown, one at a
  time, a second press to forget, none on a fallback store. Search uses `panel_search`, which records nothing.
  Both need a running server, so Part 2's design has to settle first when the plugin may start one: only on an existing
  database, and how it avoids migrating a store that an agent's older engine still uses.
- **Publishing (Part 5):** package `@strvmarv/paseo-total-recall`, plugin ID `total-recall`. It is versioned and
  released with total-recall, so its `package.json` joins the version files in `scripts/sync-version.js` and
  `release-please-config.json`, and `release.yml` publishes it after the main package. npm trusted publishing for the
  new package has to be set up once by the owner on npmjs.com.
- **Privacy (Part 5):** the plugin sends nothing to anyone itself, but memory text shown in the panel travels over
  Paseo's own connection to each device the owner uses. `PRIVACY.md` and `OVERVIEW.md` say so.

## Left to the builder

Component structure, exact spacing and icons, contract field names, the timeline buffer's form, and the order of work
inside Part 1. The minimum Paseo version is the lowest that has every API used, and at least 0.19.0 (workspace layout).
