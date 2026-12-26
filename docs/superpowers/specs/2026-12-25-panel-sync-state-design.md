# The Sync tab shows git sync and archive state, with Sync now

Parent: #350, Part 1 (docs/superpowers/specs/2026-12-25-panel-sync-tab-design.md)

## Goal

A person sees in one panel tab how git sync and the transcript archive are doing, and runs one sync from there,
without leaving the session and without the assistant.

## Non-goals

- Answering review items or releasing held-back memories (Part 2). Setting up, joining or leaving (Part 3).
  Backfill, embed or turning the archive off (Part 4).
- A change to `panel status`, `Overview`, the line bar, or to how sync and the archive behave.
- Showing the text of any memory, review item or session, or a sync error's text.

## Approaches

1. **A new read-only command, `panel sync` (chosen).** The parent decided on machine-readable output read by a
   separate command, run only while the tab is shown.
2. More keys in `panel status`. It runs on every turn; this would slow it for a tab nobody may open.
3. The panel parses `sync status` and `transcripts status`. Two processes, and text made for people.

## Engine

`total-recall panel sync [--json]`: exits 0 whatever it could read, and a value it could not read is null, as
`panel status`. It reads `config.toml` as it is on disk now, not what a running server started with. It writes
nothing, creates nothing, migrates nothing, takes no lock and uses no network; a `git` call has the time limits
`panel status` uses. The two sections fail independently. The plain-text form prints the same facts.

It reuses the logic behind `sync status` and `transcripts status`, moved where both can call it, so the tab and the
commands agree. Their output does not change. Every database is opened read-only, as `panel status` opens it, for the
archive too: `transcripts status` opens its store read-write, so the archive figures need a read-only open (with
`sqlite-vec` loaded, which the embedder fingerprint check needs). A database that cannot be opened that way (only one
of its `-wal`/`-shm` files is left) is not counted. One known difference: a recorded "repository recreated" error
reads as `notJoined` here, as in `panel status`, though `sync status` may still print `joined`.

### Git sync section

One state, in this order:

| State | When | Also given |
|---|---|---|
| `unavailable` | the storage is `postgres` or `cortex` (by the effective configured mode) | the storage |
| `broken` | the mode is `git` and sync cannot work: no usable remote or branch, or no `git` | the reason, the same text the server logs at startup, which never holds the address |
| `notSetUp` | the mode is not `git` | |
| `notJoined` | the mode is `git` and the join check says this machine is not joined, or the recorded last error says the repository was recreated, or no repository is recorded | the repository and branch, when configured |
| `joined` | otherwise | the repository and branch, last success, whether the last try failed, items waiting (pins, conflicts, held deletions), memories held back |

The repository is given with any credentials removed, as `sync status` prints it. The error text is not given. When
the join check or the counts cannot be read, the section is null: unknown, not zero.

The startup check of the `git` mode and this command decide "can sync work" with the same code. A `git` older than
2.28 passes that check but cannot sync, so this command also reports it as `broken`, with `sync status`'s wording.

Unlike `panel status`, which answers null for both, the shared logic tells "no repository recorded" from "could not
be read": in `git` mode a missing database file or no recorded repository is `notJoined`. `panel status` output does
not change. An unreadable `config.toml` makes both sections unknown.

### Archive section

Whether the archive is enabled; whether it is supported (not with `postgres`); and when its tables exist: sessions,
chunks, chunks waiting for embedding, chunks that could not be embedded, the embedder state (ready, or words only
and why) and the last embed run. An archive that is not counted says one of three fixed reasons: absent, needs an upgrade, or could not be read. The
embedder's reason is fixed text too. No session, project or path is given, and no exception text.

## Panel

- A fifth view tab, `Sync`, after `Stats`, in the terminal and the desktop app, from the build that has `Search`
  (Claude Code 2.1.355). The command buttons stay on `Overview` only.
- It is read when the tab is pressed, when the sidebar opens with the tab selected, at the end of a turn, once a minute, and after a sync of the panel's, only
  while the view is shown and the pane is placed; one read at a time, given up after a time limit. A failed read
  keeps what was shown; with nothing to keep the tab says it could not read it. An engine without the command reads
  `not available here`.
- What a read gives is kept while the person moves between views and dropped on `/clear`, `/resume` and a reload,
  as the other views'.

### What it draws

Before the first read ends the tab says `reading…`; a section the engine could not read says `unknown`.

| State | GIT SYNC section |
|---|---|
| `joined` | the age of the last success (or `not synced yet`), `last try failed` when it did, repository and branch, `<n> waiting for you` and `<n> held back` when above 0, and `Sync now` |
| `notJoined` | `not joined on this machine`, repository when known, and the command `total-recall sync join <address>` |
| `notSetUp` | one line saying memories can be shared between machines through a private git repository the person owns, and the commands `total-recall sync join <address>` and, for an empty repository, `total-recall sync init --url <address>` |
| `broken` | `sync cannot run here` and the reason |
| `unavailable` | `git sync is not available with <storage> storage` |

`<address>` is that literal placeholder, never a filled-in address. Commands are shown in the short `total-recall …`
form with one line under them: `not on your PATH on a plugin install: ask Claude for the command`. Parts 3 and 4
show commands the same way.

`Sync now` is the run `Overview`'s `Sync` starts, under the same one-at-a-time rule. While it is out the section says
`syncing…` and has no button; when it ends the toast is as today and the section shows one line with the same
ending until the next run or a reset.

| Archive | TRANSCRIPTS section |
|---|---|
| off | `off`, one line on what it stores (your prompts and the replies, on this machine only, never synced) and `total-recall transcripts enable` to run in a terminal. Stored counts are shown when there are some |
| on | `on`, sessions, chunks waiting and failed when above 0, the embedder state and the last embed run |
| not counted | `on` or `off`, and why it was not counted |
| `postgres` | `not available with postgres storage` |

Everything from the engine is drawn as plain text with control and bidirectional characters removed. Nothing the tab
shows or does reaches the model. A value that is null is left out or called unknown.

## Docs

`docs/panel.md` gets a section for the tab; `AGENTS.md`'s panel rows name the command and the view.

## Testing

Engine: each git state and each archive state from seeded stores and configuration, unreadable parts giving null,
and that nothing is created or written. Panel: the model for each state, when a read runs and when it does not, the
`Sync now` states, and that nothing is submitted to the model.

## Deviations from the parent design

- The parent's done-when says the tab shows what `sync status` reports. Two cases differ: a recreated repository
  reads `notJoined` (as in `panel status`), and an old `git` reads `broken` where the server's startup accepted it.
- `notSetUp` and `notJoined` also show commands as text, which Part 3 replaces with buttons.
