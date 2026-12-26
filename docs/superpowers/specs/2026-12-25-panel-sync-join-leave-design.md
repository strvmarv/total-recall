# Start, join and leave git sync from the tab

Parent: #350, Part 3 (docs/superpowers/specs/2026-12-25-panel-sync-tab-design.md)

## Goal

A person turns git sync on or off from the panel's `Sync` tab, and a session that is already running starts or
stops background sync to match, without a restart. Setting sync up is one of the four terminal-only jobs the parent
names as pain.

## Non-goals

- Backfill, embed and turning the archive off (Part 4).
- A branch field. `sync join --branch` stays a terminal option.
- Any change to what `sync init`, `join` or `leave` do or refuse, to the sync cycle, or to when the timer runs.
- Re-reading any setting other than `storage.mode` and `[git_sync]`. Switching the storage backend still needs a
  restart.
- A way for `config_set` to change `storage.mode` or `git_sync`.

## Approaches

How the running server notices a change:

1. **Check the file every few seconds (chosen).** Same behaviour on every OS and file system, survives editors that
   replace the file, easy to test. Costs a small read every 5 s and a few seconds of delay.
2. An OS file watcher. Immediate, but watchers miss or repeat events on atomic renames and synced folders, so it
   still needs debouncing and a fallback check.
3. Re-read on each tool call. No background work, but an idle session would not follow until used.

## Server

**Who follows.** A server that opened the local store because the configuration asked for it: storage names
`sqlite`, `git` and `sqlite (git failed)`. A server configured for `cortex` or `postgres`, its `(… failed)`
fallback included, does not check the file.

**The check.** Only the MCP server (`serve`) runs it. Every 5 seconds it looks at `config.toml`. It acts when the
file's content or last-write time differs from what it last applied and both were the same on the check before, so a
half-written file is never applied; a change is therefore followed within about 10 seconds. A file that cannot be read
or parsed changes nothing and writes one line to stderr per distinct failing content. A missing file is the default
configuration. The configuration is loaded as at startup.

**What it applies.** Only the effective storage mode and the `[git_sync]` settings. When neither differs from what is running, nothing happens, with the exceptions below. Otherwise:

| The configuration now says | The server |
|---|---|
| `git`, and sync can work | stops the timer it has, if any, and starts one for these settings; storage is `git` |
| `git`, and sync cannot work (the startup check) | stops the timer; storage is `sqlite (git failed)`; the reason goes to stderr as at startup |
| `local`, or `cortex` or `postgres` | stops the timer; storage is `sqlite` (another backend needs a restart) |

A new timer behaves as one started at startup: first run one `interval_seconds` later, none when the interval is 0.

**The exceptions.** Two states can recover while the settings stay the same, so for them any new write of the file (as a
repeated `sync join` makes) counts: a timer that stopped itself for the rest of the process (a public repository, or no
`git`) is replaced, and a `sqlite (git failed)` server runs the startup check again.

**Retiring a timer.** Its run in progress is cancelled, which records nothing, and its database connection is closed
once that run has ended. At exit the check is stopped first; then every timer, retired ones included, is cancelled and
waited for as the single timer is today. The check writes nothing to stdout, runs no `git` command and makes no
network request.

**What follows.** Every later answer that carries the storage name (`status`, `session_start`, `session_refresh`
and any other) gives the current one, and the `status` tool's `sync` block is present exactly when the storage is
`git`, for the current repository and branch. `config_get` is unchanged.

## Panel

Where the `Sync` tab is (terminal and desktop, Claude Code 2.1.355 or later). The field, `Join` and `Start new` are
in the desktop app only, as `Search` is: a text field does not work right in a terminal. `Leave` is in both.

| Git state | Added to what the section shows today |
|---|---|
| `notSetUp` | desktop: an address field, `Join`, `Start new (empty repository)`. Terminal: unchanged (the commands) |
| `notJoined` | on desktop the description line `notSetUp` shows, the same controls, the field filled with the known repository unless the shown text contains `***` or is 500 characters or longer (the engine cuts it there); `Leave` in both |
| `joined` | `Leave` |
| `broken` | `Leave` |
| `unavailable`, unknown | nothing |

On desktop the two command lines and their "not on your PATH" hint give way to the field and buttons.

**Join and Start new** run `sync join <address>` and `sync init --url <address>` with what the field holds; an
empty or blank field does nothing. While one runs the section says `joining…` or `starting…` and has no button.
One setup command or sync of the panel's runs at a time. A run is given up after 10 minutes and said not to have
finished.

**After success** the panel says so, adds a fixed line that the repository must be private because it holds the
memories in plain text (the engine's own notices about an unchecked repository are not shown), and at once runs the
same sync as `Sync now`, which shows how it ended. The engine's `note:` lines are shown, from either output.

**A refusal** is shown in the section as the engine gave it (its name, its text and its `note:` lines), as plain
text with control and bidirectional characters removed. It stays until the next run, `/clear`, `/resume` or a
reload, and the field keeps the address. A failure with no refusal line says it failed. The address and the
refusal text are never logged.

**Leave** needs a second press (`Leave`, then `Confirm leave`, at least 500 ms apart, as the panel's other
confirms), says that memories and the repository are kept, and runs `sync leave`. A refusal (for example while a
sync runs) is shown as above.

After any of the three, the tab, the `Overview` status line and its warnings are read again, and once more 15 seconds
later, when the server has followed.

**The storage name follows changes made elsewhere** (a terminal, a hand edit, another session). Whenever the panel
reads its status (a press, the end of a turn, every 5 minutes with the sidebar placed) and the session's server runs
on local storage, it also asks that server's `status` tool for the storage name and uses it, `(git failed)` and its
warning included, in the sidebar, the line bar and `Memory`. A name held from an earlier `session_start` no longer
overrides it. If the call fails, what was held stays.

None of this reaches the assistant.

## Documentation

`docs/panel.md`, the git sync part of `docs/configuration.md`, and `AGENTS.md`.

## Deviations from the parent design

- The address field and its two buttons are desktop only; the parent places the tab, and by implication the field,
  in the terminal too. Decided with the owner after the `Search` field was withdrawn from terminals (#356).
- A successful join or start runs a sync at once. The parent does not say either way.

## Left to the builder

The shape of the watcher and how the storage name and sync block become replaceable; the exact wording of the
panel's own lines.
