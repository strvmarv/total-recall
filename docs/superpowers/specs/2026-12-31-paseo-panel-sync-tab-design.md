# The Paseo panel's Sync tab

Part 5 of `2026-12-30-paseo-panel-redesign-design.md`. Everything there and in
`2026-12-30-paseo-panel-memory-actions-design.md` still holds unless this document says otherwise.

## Intent

A person whose memories are shared through git sync can see in Paseo whether sync works, run it, and answer what it
holds for them, without a terminal and without asking an agent.

## Goals

- A fourth tab, `Sync`, after `Memory`: git sync's state, `Sync now`, and everything that waits for an answer.
- Every answer the Claude Code panel's Sync view offers: `Approve`, `Decline`, `Keep current`, `Use loser <n>`,
  `Delete`, `Restore`, `Unblock`, with the same second presses, warnings and refusals.
- No press upgrades the database under an agent that runs an older engine.

## Non-goals

- Join, start and leave. The transcript archive, its state included.
- Merging a conflict by hand and answering everything at once: these stay on the command line.
- A button that asks an agent to review. A change to the composer pill.
- Engine changes. `panel sync`, `panel review` and the `sync` commands are in released engines. The check (`panel
  act`) is Part 4's and is not: it ships in the release that ships this panel. With an older engine the tab shows state
  and items, and its buttons are off.

## Constraints

- Plugin API 0.22.4. Owner-only calls, as the other tabs.
- `sync now`, `sync review` and `sync unblock` run the database's migrations when they open it. `panel sync` and
  `panel review` only read.
- Texts of review items come from other machines. They are drawn as plain text and reach no prompt.
- Logs hold no memory text, repository address or engine error output.

## Approaches

- **Check, then run the Claude Code panel's commands (chosen).** Part 4's read-only check (`panel act` with `{}`)
  runs before each press that writes; a refusal stops the press. No engine change. An upgrade of the database that
  lands between the check and the command is not caught, which is very unlikely.
- **Send answers through `panel act`.** Check and write in one run, but it needs new engine code, `sync now`
  included, and makes a second path to the same actions. Not chosen.
- **Run the commands with no check.** Brings back the problem Part 4 avoided. Rejected.

## The tab

```
Agent   Work   Memory   Sync

GIT SYNC                         synced 4m
owner/repo · main
2 waiting for you · 1 held back
[ Sync now ]
synced: 3 applied                           <- how the last run here ended

WAITING FOR YOU (2)
▸ New pin     Open a git worktree before…
▾ Conflict    Deploy billy with…
     current
     Deploy billy with make deploy
     loser 1 (laptop, …)
     Deploy billy with ./deploy.sh
     [ Keep current ]  [ Use loser 1 ]

HELD BACK (1)
▸ Looks like a secret   token=…
```

Cards, buttons and headings are those of the other tabs.

### State

| State | The GIT SYNC card |
|---|---|
| joined | the age of the last success or `not synced yet`, `last try failed` when it did, repository and branch, the two counts, `Sync now` |
| not joined, not set up | says so, names the repository when known, and gives the `sync join` / `sync init` command to run in a terminal |
| cannot run | `sync cannot run here` and the reason |
| postgres or cortex storage | `git sync is not available with <storage> storage` |
| unreadable | `unknown` |

The states and words are the Claude Code panel's (`sync-logic.js`), without its join form, `Leave` and archive
section. An engine that lacks `panel sync` or `panel review` reads `update total-recall to see sync here`; no engine
and no data folder read as they do on the other tabs.

### Sync now

- The daemon starts `sync now` (limit 10 minutes) and answers at once; the run goes on when the tab is closed. The tab
  reads whether a run is out and how the last one ended with the state. (Why: the app's limit for one call is not
  known and a sync may outlast it.)
- One run at a time for the daemon, whoever pressed. While one is out the card says `syncing…` and has no button.
- The ending is worded as the Claude Code panel words it (`syncEndText`), never with the engine's own text. It is
  kept until the next run or a restart of the plugin.

### Answering

- The list, its rows, the opened item, its buttons, warnings and the cases that cannot be answered follow
  `review-logic.js` (`docs/panel.md`, "Answering what waits"). One row is open at a time; the item is read when it is
  opened. A heading shows 50 rows with `Back` and `More`.
- One answer at a time for the daemon, 60 s limit. While it is out the row says `working…`. When it works the row
  closes; when refused, the reason shows under the row; when it does not finish, `the answer may not have happened`.
  In every case the list and the state are read again.
- An answer sends the shown hash of the text the person saw, as the command does, so an item that changed since is
  refused.

### The check before a write

`Sync now` and every answer first run the check. When it refuses, nothing else runs and the tab says why: Part 4's
reasons, worded for this tab (`update total-recall to sync or answer here`, not `to change memories here`). The tab also asks it when shown, and hides the buttons while it refuses; state and texts stay
readable.

### When it reads

Only while the tab is on show: on opening it, once a minute (every few seconds while a run is out), at the end of the
focused agent's turn, and after a run or an answer. The list is read again only when the waiting or held-back count
changes, after a run or an answer, and on opening. A failed read keeps what was shown. After a run or an answer the
`Memory` tab's lists are read anew when next shown.

### From the Agent tab

The status chips that report sync (age, items to review) open the `Sync` tab when pressed.

## Parts of the how

- The pure logic is shared, not rewritten: `sync-logic.js`, `review-logic.js` and `archive-logic.js` (which the first
  imports) join the list in `scripts/sync-paseo-logic.js`.
- Reading and running live in a daemon module beside `server/actions.js`, using `run-panel.js` and the same folder
  settings; rules that can be tested without a host are in `.js` with Node tests.
- `PRIVACY.md` and `paseo/README.md` say that `Sync now` in Paseo pushes and pulls memories, as the command does.

## Testing

Node tests for the daemon module (the check before each write, one run at a time, endings, no text in logs) and for
any new rule. The screens are checked by hand in a real Paseo app with an engine built from this branch. Waiting
items are made in a throwaway repository and data folder, with a second simulated machine, and answered there. The
person's own repository gets only the state view and one `Sync now`.

## Left to the builder

Component structure, contract names, the polling intervals within the above, spacing and icons.
