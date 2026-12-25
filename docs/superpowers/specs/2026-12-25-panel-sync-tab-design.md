# A Sync tab in the panel

Date: 2026-12-25. A parent spec: it is delivered as docs only, and each part becomes its own ticket.

## Goal

Git sync and the transcript archive are set up and looked after with terminal commands a person has to know. The
panel shows only a sync clause, a few warnings and two buttons (`Sync`, `Review`). A `Sync` tab gives one place to
set them up, see how they are doing, answer what waits for the person and run upkeep. The owner named all four as
pain today.

Success: on a machine with git sync or the archive, the everyday jobs (seeing state, syncing, answering, joining,
leaving, backfilling) are done from the panel, and only the steps that are deliberately kept for a person at a
terminal still need one.

The content of the tab, approved as a mock-up (not a final layout):

```
 Overview  Memory  Search  Stats  SYNC
 GIT SYNC                     synced 4m
   github.com/you/tr-sync · main
   Sync now   Leave
 WAITING FOR YOU (3)
   > New pin from laptop: "Use pwsh on..."
 HELD BACK (1)
   > "Deploy notes: token..."  looks like it holds a secret
 TRANSCRIPTS                  on
   412 sessions, 178 chunks to embed
   Backfill   Embed   Turn off
   To prune or forget, run in a terminal:
     total-recall transcripts prune --older-than 90d
```

## Non-goals

- Cortex. It has its own plugin.
- Typing a merged conflict text in the panel.
- Buttons for `transcripts rescan`, `reproject` or `unforget`.
- `total-recall ui`, the line bar, phone, VS Code and other hosts.
- Changing how sync or the archive behave, when they run or what they record, apart from the server following a join
  or leave without a restart (Part 3).

## Shared decisions

- **The panel runs the engine.** Buttons and fields run `total-recall` commands directly, and the engine gains
  machine-readable output for what the tab shows. Chosen over sending fixed prompts to the assistant (tokens, item
  text in the conversation, only between turns) and over pages in `total-recall ui` (not the side panel). The
  existing commands' text output stays.
- **Where the tab is.** A fifth sidebar view after `Stats`, in the terminal and the desktop app, wherever the view
  tabs are drawn and the panel can draw a text field (Claude Code 2.1.355 or later, as `Search`). Surfaces without it
  keep today's behaviour.
- **Terminal gates stay.** A command that only runs for a person at a terminal (`transcripts enable`, `prune`,
  `forget`, `embed --rebuild`) is shown in the tab as a command to run. No part adds a flag or other way past such a
  gate, and `config_set` gains no way to change `storage.mode` or `git_sync`.
- **Nothing reaches the model.** Nothing the tab shows or does enters the conversation or costs tokens. Memory,
  review and repository text is never logged and is drawn as plain data with control and bidirectional characters
  removed, as `sync review` already does.
- **Reading changes nothing:** no write, migration, new file or network request. `panel status` stays as light as it
  is; what only the tab needs is read by a separate command, run only while the tab is shown.
- **Changes.** One at a time; one that fails leaves the row as it was and says so. A button that deletes, publishes
  something held back, overwrites another machine's change or stops sync needs a second press.
- A value that cannot be read is left out or called unknown, never shown as 0.
- `docs/panel.md` changes with each part.

## Breakdown

### Part 1: The Sync tab shows git sync and archive state, with Sync now
Scope: the tab itself. Git sync: whether it is set up and joined, last success, whether the last try failed, repository and branch, how many items wait and how many memories are held back, and a `Sync now` button that says how the run ended. A git setup that cannot work (`sqlite (git failed)`) shows why, by checking the current settings and `git` again; `cortex` and `postgres` storage, their fallbacks included, say git sync is not available here. The state shown is what `config.toml` says now, read from disk. Archive: on or off (off says what it stores and shows the `transcripts enable` command), sessions, chunks waiting or failed, embedder state, last embed run. No answering, setup or upkeep buttons. `Overview` keeps its status line, warnings and `Sync`.
Depends on: none
Done when: on a joined machine and on one that is not set up, the tab shows the state the `sync status` and `transcripts status` commands report, and `Sync now` runs one sync and says how it ended.

### Part 2: Answer review items and release held-back memories
Scope: in the tab, new pins from other machines and edits of pinned memories (`Approve`, `Decline`; declining an edit shows the command line's warning that it replaces the change elsewhere and needs a second press), conflicts (`Keep` the current text, or use a losing text, which needs a second press) and held deletions (`Delete` and `Restore`, each with a second press, since either undoes what one machine did; an accepted local deletion reads `accepted, removed at the next sync`, offers no second `Delete` and is not counted as waiting), one at a time, with no answer-all button. A row opens to the full texts. Answers carry the shown hash and the engine's own stale checks apply; a refusal is shown and the list read again. Every held-back memory is listed (not only the first 20 that `sync status` prints), with its reason and everything the secret check reads: text, tags, project and scope. Only one held back as a suspected secret has `Unblock`, with a second press that says it will be published though it looks like it holds a secret; the engine's unblock takes a hash over all of those fields as shown and refuses if any changed since. Other reasons (too large, too many tags and so on) show what would fix them and have no button. One that cannot be shown in full and unchanged (too long for the pane, or holding control or bidirectional characters) has no button either; the tab shows the `sync unblock` command instead. `Overview`'s `Review` button and its `sync items to review` warning lead to this tab instead of sending a prompt. Replaces issue 281 (part 3 of 4 of issue 276), which is closed with a link once this part's ticket exists.
Depends on: Part 1
Done when: every kind of waiting item except a typed merge, and every memory held back as a suspected secret, can be read and answered in the tab, and the command line shows the same answers.

### Part 3: Start, join and leave git sync from the tab
Scope: on a machine that is not set up or no longer joined, one line on what git sync does, an address field, `Join`, and `Start new` for an empty repository; the engine's refusals are shown as answered. `Leave` with a second press, keeping memories and the repository, also offered when the git setup cannot work. The running server notices that `storage.mode` or `[git_sync]` changed in `config.toml` and starts, stops or retargets background sync without a restart, however the change was made and in every running session; no other setting is re-read. The storage name and sync state the server reports follow. Only a server running on the local store (`sqlite`, `git` or `git failed`) starts or stops sync; a `cortex` or `postgres` one needs a restart.
Depends on: Part 1
Done when: a person can start or join a repository and leave it from the tab, and background sync starts and stops in a running session without a restart.

### Part 4: Transcript archive upkeep from the tab
Scope: with the archive on, `Backfill`, `Embed` (never `--rebuild`) and `Turn off` (second press, keeps what is stored). A long backfill or embed runs in the background, shows that it is running and is not started twice by this panel; a lease another process holds reads as already running, and a run the panel had to cut off says so. `Turn off` stays available while one runs and says that the running job will finish. `prune`, `forget` and `embed --rebuild` are shown as commands to run in a terminal.
Depends on: Part 1
Done when: a person can backfill, embed and turn the archive off from the tab, and sees the commands for the steps that need a terminal.
