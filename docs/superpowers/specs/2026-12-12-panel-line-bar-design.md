# A one-line bar and command show total-recall in Claude Code

Parent: #193, Part 1 (docs/superpowers/specs/2026-12-12-claude-code-panel-design.md)

Detail shared by the parts is in `2026-12-12-claude-code-panel-notes.md`, and the drawings are in
`../mockups/2026-12-12-claude-code-panel.md`. This spec says what Part 1 builds. Where it says nothing,
the notes apply to the slice Part 1 draws.

## Intent

total-recall does its work out of sight. Part 1 is the first thing a person sees of it: one line above the
Claude Code prompt that counts this session's searches and stores and shows what the pinned directives
cost, with a command to turn it on or off. It also sets up the two things every later part builds on: the
read-only status command and a way to load the mod while it stays switched off.

## Goals

- `total-recall panel status [--json] [--project-dir <dir>]`, read-only, with the storage and pin values.
- The line bar above the prompt.
- `/total-recall-panel sidebar | line | off | status`, with the choice kept across sessions.
- A harness that loads the switched-off mod for tests and live checks.

## Non-goals

- The sidebar, the first-time card, tasks and the `used` counter (Part 2).
- Token usage (Part 4), anything that needs attention (Part 5), git sync (Part 6).
- Loading the mod for users, and user documentation (Part 7).
- Changing how `session_start` or the hot-tier budget estimate tokens.

## Anti-goals

- A bar that writes to the database, migrates it, creates a file, downloads the engine or delays a prompt.
- A value shown as 0 because it could not be read.
- Anything added to the model's context.

## Constraints

The parent's Shared decisions apply in full. In short: the mod is not loaded for users, no version bump,
one read-only source, unknown is not zero, no hook waits on the engine, only this plugin's already
provisioned engine runs, no other host changes, the logic is plain JavaScript tested with Node 20, and the
engine code is NativeAOT-safe.

## Approaches

**How the mod finds the engine**

1. **Run `hooks/engine-path.js` with `node` (chosen).** It already is the one rule for "which engine may a
   Claude Code hook run", and it has tests. The mod runs `node <$.plugin.root>/hooks/engine-path.js`, which
   takes no argument and finds the engine from its own location.
2. **Repeat the lookup inside the mod with `$.fs`.** One process fewer, but a second copy of the rule that
   can drift from the first.

**What a pin costs**

1. **Characters ÷ 4, in the status command only (chosen by the person).** The same estimate the transcript
   tools use. On three real pinned directives it gives 157 tokens.
2. **The engine's words × 0.75.** Matches `session_start`, but gives 73 for the same text, probably about
   half the true count.
3. **Correct the shared estimate everywhere.** Also changes what fits in the hot-tier budget on every host,
   which is its own change.

The overall approach (a read-only engine command the mod runs) was chosen in the parent design.

## The status command

`total-recall panel status --json [--project-dir <dir>]` prints one line of JSON and exits 0. Without
`--json` it prints a short plain-text summary of the same values. `--project-dir` defaults to the working
directory.

| Value | Meaning |
|---|---|
| `storage` | the configured mode, decided as `ServerComposition.OpenConfigured` decides it: `sqlite`, `git`, `cortex` or `postgres` (a connection string with no mode is `postgres`) |
| `pins.count` | the number of pinned entries that would be injected for that project |
| `pins.tokens` | `ceil(characters / 4)` of the block `PinnedBlockRenderer` renders for them |

- The pins are the ones injection would pick: sticky memory and knowledge entries, scoped to the project of
  `--project-dir` unless `tiers.pinned.project_scoping` is off. The per-turn reminder line is not counted.
- It opens the database as `GitSync/ReadOnlyDatabase.cs` does. It runs no migration and no pragma, and
  creates no file or directory.
- A value it cannot read is `null`, and one failing value never drops another. No database, a single
  pending `-wal` or `-shm` file, or a schema too old for the query give `pins: null`.
- The one dependency: if the config cannot be read, `storage` and `pins` are both `null`, because neither
  the backend nor the pin scoping is then known.
- In `postgres` mode `pins` is `null`: the command does not connect to a server. In `cortex` mode pins are
  local, so they are read.
- It uses no network.

Later parts add values to the same object, so a reader ignores names it does not know.

## The mod

`hooks/panel/` holds `register.tsx` and the logic in plain `.js` files that Node tests can load.
`types/index.d.ts` declares the mod's state, and `types/` joins the `files` list of `package.json`.

**Engine status.** Refreshed at session start, on each prompt and at the end of each turn, at most once a
minute, or after ten seconds following a failure. No hook awaits it. Nothing runs in a non-interactive
session.

**Counters.** A successful `memory_search` or `kb_search` adds one to searches, and a successful
`memory_store` adds one to stored, under both the plugin's server prefix and the standalone one, subagent
calls included. They start at zero in a new session and after `/clear` or `/resume`, which raise
`session.end` with reason `clear` or `resume` and no new `session.start`. A reload of the mod keeps them.
They count with or without an engine.

**The bar.** One line above the prompt:

| State | Line |
|---|---|
| normal | `● total-recall · 3 pins ~157 tok · searches 14 · stored 3` … `Hide` |
| pins unreadable | `● total-recall · searches 14 · stored 3` … `Hide` |
| no engine yet | `● total-recall · engine not installed yet · searches 0 · stored 0` … `Hide` |
| status failed | `● total-recall · status unavailable · searches 2 · stored 0` … `Hide` |

- Both counts are in every state, zeros included: they are the mod's own and always known. Where the
  mockup draws a state without them, this rule wins.
- Before the first status arrives the pin part is left out.
- A real count of no pins reads `0 pins`. One pin reads `1 pin`.
- In a narrow terminal the end of the text is cut first and `Hide` stays.
- It adds its line without replacing what else is drawn above the prompt, and draws nothing of its own
  while a survey is showing there.
- `Hide` selects `off`.

**The choice.** Kept in the mod's store (`$.store`), default `sidebar`. There is no sidebar until Part 2,
so in this part `sidebar` and `line` both draw the bar, and there is no `Sidebar` button.

**The command.** `/total-recall-panel sidebar | line | off` sets the choice and says what is now shown.
`status` prints the engine's plain-text summary, or why there is none. Anything else prints the usage line.
The answer is for the person and is not sent to the model. The command works before the engine is
installed.

**Failures.** Every hook catches its own errors, logs one line with the error's name only, and blocks and
rewrites nothing. A missing engine, a non-zero exit, a timeout or unreadable JSON give the states above,
and a background refresh never raises a toast.

## Loading the switched-off mod

Neither `"modules"` in `hooks/hooks.json` nor `"types"` in `.claude-plugin/plugin.json` changes in this
part, so no install loads or even reads the mod. A script makes a temporary copy of the plugin with both
added. Tests and live checks use that copy. Part 7 adds the two entries to the real files.

## Testing

- **C#:** the status command over a seeded database (pins of both kinds, a pin scoped to another project),
  an empty one, a missing one, one with a pending write-ahead log, an old schema, `postgres` mode (named or
  implied by a connection string) and an unreadable config. It leaves database and write-ahead log
  byte-identical and creates no file.
- **Node, in `test:shim`:** parsing the status, when a refresh is due, the counters, the command's words,
  the text of each bar state, and the copy script.
- **`claude plugin validate` and `claude plugin test`** on the temporary copy, for the hooks and the drawn
  bar, including that an engine which never answers does not hold up a prompt and that a non-interactive
  session runs no process. CI has no Claude Code, so these run locally and their output goes in the pull
  request.
- **A live check** in a real terminal with a locally published engine in `binaries/<rid>/` and
  `TOTAL_RECALL_HOME` set to a scratch directory, so the person's own database is not touched: the bar
  shows the pins, a search and a store raise the counts, `/clear` and `/resume` set them back to zero, and
  each command choice takes effect and survives a new session. It confirms that a command's answer does not reach the model. What cannot be driven from
  the build session is listed in the pull request as a check to do before merging.

The contributor notes (`AGENTS.md`) are updated. There is no user documentation yet.

## Deviation from the parent design

The notes say pin tokens are "estimated with the engine's existing token heuristic". This part counts
characters ÷ 4 instead, for the reason under Approaches. `session_start` keeps reporting its lower figure
until that estimate is changed on its own.

The mockup draws the `engine not installed yet` line without counts, and the `status unavailable` line with
searches only. This part shows both counts on every line, as the notes say counts still show without a
status.

The notes and the mockup give the bar a `Sidebar` button while the choice is `line`. There is no sidebar
until Part 2, which adds the button.

## Left to the builder

JSON field names beyond those above, the module split inside `hooks/panel/`, the wording of the command's
answers and the plain-text summary, number formatting, timeouts, and how the copy script gathers files.
