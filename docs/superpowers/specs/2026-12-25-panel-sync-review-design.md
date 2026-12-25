# Answer review items and release held-back memories

Parent: #350, Part 2 (docs/superpowers/specs/2026-12-25-panel-sync-tab-design.md)

## Goal

A person reads, in the panel's `Sync` tab, everything git sync is holding for them, and answers it there: new pins,
edits of pinned memories, conflicts, held deletions, and memories held back as suspected secrets. They do not have to
learn the `sync review` commands, ask the assistant or spend tokens.

## Non-goals

- Typing a merged conflict text in the panel (`sync review merge` stays on the command line).
- Answering every item at once.
- Setting up, joining or leaving (Part 3), archive upkeep (Part 4).
- A change to what sync holds back, when it syncs, or what `sync review` and `sync unblock` print today.
- A sync started by an answer. What an answer leaves to be sent goes with the next sync, background or `Sync now`.

## Approaches

1. **A new read-only command, `panel review` (chosen).** It gives the items and held-back memories as JSON; answers
   run the existing `sync review` verbs and `sync unblock`. One new output format to keep stable, and the panel and
   the command line agree because they answer through the same code.
2. `--json` on `sync review list` and `show`, plus a command listing held-back memories. Usable by scripts, but more
   public surface, and the panel would make several calls.
3. The items inside `panel sync --json`. That read runs every minute while the tab is shown, and would read every
   text each time.

## Engine

### `total-recall panel review`

Two forms, both read-only as `panel sync` is (no write, migration, new file, lock or network), both exiting 0 whatever
they could read:

- `panel review --json`: the list. All entries are given; the panel does the paging. One entry per review item (the kinds, ids and order of `sync review list`: kind,
  id, state, direction where it has one, arrival time) and one per held-back memory, all of them (id and reason),
  each with a one-line preview of its text. A list that could not be read is null, not empty.
- `panel review show <id> --json`: everything held for one id, in full. For a review item: what `sync review show`
  prints (texts uncut, losers numbered newest first, machine, project, scope) and the shown hash. For a held-back
  memory: the reason, text, tags, project and scope, the hash to release it with, and whether it can be shown.

Text in either is cleaned as `sync review list` cleans it (control characters other than newline and tab, line and
paragraph separators and bidirectional controls removed). A held-back memory **cannot be shown** when cleaning would
change its text, a tag, its project or its scope, or when those together are over 60,000 characters; then no text is
given, only the fact, and no hash.

The review items come from the existing review service's read; no second copy of its rules.

### `sync unblock <id> --shown <hash>`

A new optional flag. The hash covers the text, tags, project and scope (the key the secret check already stores).
Inside the same transaction as the other checks, a hash that is not the current one is refused (`stale-item`: nothing
changed). Without the flag the command behaves as today.

## Panel

### Where the items are

Under `GIT SYNC` in the `Sync` tab, when this machine is joined and there is something: `WAITING FOR YOU (n)`, then
`HELD BACK (n)`. One line per item: a plain kind (`New pin`, `Pinned edit`, `Conflict`, `Held deletion`, or for a
held-back memory its reason) and the preview, cut to the pane. A press opens the row under itself; one row is open at
a time; pressing it again closes it. With nothing waiting neither heading is drawn. A list that could not be read says
`could not read what is waiting`. An engine without the command keeps today's counts and says nothing more, and there `Review` does what it does today.

Each heading shows 50 rows at a time, in the list's order, with `Back` and `More` buttons and `<first>-<last> of <n>`
when there are more, so every item can be reached and the drawing stays under the 100,000 characters Claude Code
draws. The open row closes when its page is left. A read that leaves a page past the end shows the last one.

The counts beside the headings are the items that still want an answer, so they match `GIT SYNC`'s figures. An
accepted local deletion is listed as `accepted, removed at the next sync`, is not counted and has no button.

### The open row

The full texts, each labelled by where it comes from (this machine, the repository, loser 1, 2, …), then what can be
done:

| Item | Buttons | Second press |
|---|---|---|
| New pin | `Approve`, `Decline` | no |
| Pinned edit (the held text and the pinned one) | `Approve`, `Decline` | `Decline`, with the command line's warning that it replaces the change elsewhere |
| Conflict | `Keep current`, `Use loser <n>` | `Use loser <n>`, with the same warning |
| Held deletion | `Delete`, `Restore` | both, each saying what it does |
| Held back, suspected secret | `Unblock` | yes, saying the memory will be published |
| Held back, any other reason | none; a line saying what would fix it | |

A second press is another button than the first, and one within half a second of it does nothing, as `Forget` today.
A held-back memory that cannot be shown, and a review item whose texts are too long to draw (over 60,000 characters
together), show the command instead (`sync unblock <id>`, `sync review show <id>`), with no button.

### Answering

`Approve`, `Decline`, `Keep current`, `Use loser`, `Delete` and `Restore` run `sync review approve|decline|keep|
swap|accept|restore` with the shown hash; `Unblock` runs `sync unblock <id> --shown <hash>`. A held deletion that
came from another machine has no shown hash: the engine instead refuses `Delete` when the memory was edited here since
it was held.

One answer at a time; while it is out the row says `working…` and has no button. When it ends:

- done: the row closes and the list and counts are read again;
- refused: the refusal's text is shown under the row, and the list and the open row are read again, so a changed item
  is shown as it now is and must be answered anew;
- cut off (after 60 seconds) or failed to run: the row says the answer may not have happened, and both are read again.

### When it reads

The list when the tab's state is read today (only while the view is shown and the pane placed), and after an answer and
after a sync of the panel's. One item's full text when its row is opened and after an answer. A read that fails keeps
what was shown. Everything is dropped on `/clear`, `/resume` and a reload.

### `Overview`

Where the `Sync` tab is drawn, `Review` (`Review sync items` among the commands) selects the tab and sends nothing to
the assistant. Where it is not (earlier Claude Code, other surfaces, the line bar), or once a list read has found that
the engine lacks `panel review`, it does what it does today. The
warnings are unchanged.

## Privacy and safety

- Item and memory text is drawn as plain text, never logged and never sent to the model. Nothing here submits a prompt.
- A refusal is shown as the engine worded it, cleaned; no other command output is shown.

## Docs

`docs/panel.md` (the Sync view, `Review`, the list of what each button changes), `docs/configuration.md` or wherever
`sync unblock` is described (the new flag), `AGENTS.md`'s panel rows.

## Testing

Engine: the list and one item of every kind from seeded stores; a held-back memory of each reason; cannot-be-shown by a
hidden character and by length; nothing created or written by either read; `unblock --shown` with the right hash, a
stale one and none; an answer through the command after a `panel review` read shows in `sync review list`. Panel: the
model for each kind, which buttons and confirms appear, the argument list each answer runs, refusal and cut-off, when
reads happen, and that nothing is submitted to the model.

## Deviations from the parent design

- The parent says answers carry the shown hash. A held deletion from another machine has none in the engine; its own
  check (edited here since the hold) stands.
- The parent names two cases for showing the command (too long, hidden characters) for held-back memories. The same is
  done for a review item whose texts are too long to draw.
