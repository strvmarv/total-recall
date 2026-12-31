# The panel (Claude Code)

The plugin adds a panel to Claude Code that shows total-recall at work: what the session has searched and stored, how much is in memory, how many pinned directives apply and how many tokens were used, how the git sync is doing, the session's tasks, in the desktop app the agents and background tasks that are running, and anything that needs your attention.

No other harness has it. [Paseo](https://paseo.sh) has a panel of its own, the [Paseo plugin](../paseo/README.md).

## What it needs

- **Claude Code 2.1.346 or later.** That is the version it was built and tested on. Older builds with mods (2.1.301, 2.1.325 and 2.1.326 were tried) show it too, except that the whole sidebar scrolls, header included. A build without mod support loads the plugin's hooks and MCP server as before and shows no panel.
- **For the sidebar in a terminal:** its fullscreen layout, and 144 columns for it to open by itself. From 110 columns you can open it with the `Sidebar` button or `/total-recall-panel sidebar`. Narrower, or not fullscreen (as under tmux by default), you get the one-line bar above the prompt instead.
- **For the sidebar in the Claude desktop app's Code tab:** nothing more. It opens by itself where the app has room for a pane, and the app decides that, so there is no column rule. Until it is placed, the bar shows with a `Sidebar` button. A minimized sidebar shows the bar's one line. Phone and VS Code get the bar.
- **The engine** that the plugin downloads on first launch. Until it is there the panel says `waiting for the engine download` and looks again every ten seconds, for half an hour. The download is retried for about twenty minutes; if the panel still waits after that, restart Claude.

It was tested on macOS. Windows and Linux have not been tried.

With a terminal and the desktop app on one session, the terminal keeps its bar unless it has itself drawn the sidebar docked. Where the terminal is too narrow for it and draws the pane above the prompt, the pane says the sidebar is shown in the desktop app; closing it there closes the desktop's too and picks the line bar.

## Turning it off

```
/total-recall-panel off
```

`/total-recall-panel sidebar` or `/total-recall-panel line` brings it back. Off means off: the panel runs nothing until you turn it on again. The only things in it that go to the network, the [issues list](#issues) and the [pull requests list](#pull-requests), also have a setting each. The choice is remembered across sessions; the default is `sidebar`. `/total-recall-panel status` prints the engine's summary to you (the model does not see it). The command does nothing in a non-interactive session, such as `claude -p`, and the panel is not shown there.

## The sidebar

| Section | What it shows |
|---|---|
| Buttons | The buttons that apply, in alphabetical order and wrapping onto a second line when they do not fit: `Bar`, `Compact` (when hot is not empty), `Hide`, `Review` (when sync items wait for review) and `Sync` (on a machine joined to [git sync](configuration.md), and not while one of the panel's own syncs, joins, starts or leaves runs). `Bar` and `Hide` are always there. `Clear` is under TASKS, or in its heading [with the view tabs](#buttons-with-the-view-tabs). A terminal and the desktop app, which have the view tabs, name and place them [differently](#buttons-with-the-view-tabs); what is listed here is what other surfaces show |
| Status line | `● ready`, the storage in use and when it was last read; on a machine joined to [git sync](configuration.md) also how the sync is doing, as `synced 12m` (the time since the last success), `not synced yet`, `last try failed` or `syncing…`; or `waiting for the engine download · restart Claude if this stays`, or `status unavailable` |
| NEEDS ATTENTION | Only when something is wrong (see below) |
| THIS SESSION | Memory and knowledge searches, results you marked used, memories stored |
| MEMORY | Hot, warm and cold memory counts, at the right of the heading how many pinned directives apply to this project (`3 pins`), and under the counts three rows of tokens used, input and output, today, over 7 days and over 30 days (see [Tokens used](#tokens-used)) |
| ISSUES | Only in a repository on GitHub that has open issues: the five most recently updated, each a link to its page, each starting with a [status mark](#status-marks) when `gh` is signed in, and `+<n> more on GitHub` when there are more open issues than that (see [Issues](#issues)) |
| PRS | Only in a repository on GitHub that has open pull requests: the five most recently updated, each a link to its page, each starting with a [status mark](#status-marks) (a draft's is 📝), and `+<n> more on GitHub` when there are more open pull requests than that (see [Pull requests](#pull-requests)) |
| RUNNING | Desktop `Overview` only, and only while there is something to list: the session's agents and background tasks, at most 8 rows, then `+<n> more`; how many are running at the right of the heading (see [Running](#running-desktop)) |
| TASKS | Only while a task is unfinished: up to five of the session's [unfinished tasks](#tasks), those in progress first, then `+<n> more`; how many are unfinished at the right of the heading; and `Clear` (which empties the panel's view only) |
| Version | The installed plugin's version, such as `total-recall v4.27.0`, at the foot of the sidebar; with view tabs, at the foot of `Overview` alone. It sits at the bottom of the pane while the sections do not fill it, and follows them when they do. `total-recall` links to the [repository](https://github.com/strvmarv/total-recall) and the version to its [releases](https://github.com/strvmarv/total-recall/releases). Left out when the plugin's manifest cannot be read |

A value that cannot be read is left out, never shown as 0. In `postgres` mode the MEMORY section is absent.

### Buttons with the view tabs

In a terminal and in the Claude desktop app's Code tab a dim rule sits above ISSUES (above PRS when there are no issues), above [RUNNING](#running-desktop) and above TASKS, in [`Memory`](#the-memory-view) above `STORED THIS SESSION` and `PINNED`, in [`Stats`](#the-stats-view) above each section but the first, and in [`Sync`](#the-sync-view) above `TRANSCRIPTS`. In the desktop app, from Claude Code 2.1.355 each of these rules is a thin line across the whole pane, and what is under it stops short of the line's end. The view tabs are then labels with a line under each, coloured under the view on show, and `Clear` is a dim word after the count in the TASKS heading. The top of the sidebar holds only the view tabs, `Overview`, [`Memory`](#the-memory-view), [`Search`](#the-search-view) (desktop app only, from Claude Code 2.1.355), [`Stats`](#the-stats-view) and [`Sync`](#the-sync-view) (from Claude Code 2.1.355). The commands are at the bottom of `Overview`, below the last section and a dim rule, drawn without a button's frame and wrapping as they need (in a terminal they scroll with the sections): `Sync now`, `Compact hot tier`, `Review sync items`, `Show as bar` and `Hide panel`. Each appears under the same condition as `Sync`, `Compact`, `Review`, `Bar` and `Hide` above, and does the same, except that from Claude Code 2.1.355 `Review sync items` selects the [`Sync`](#answering-what-waits) tab and sends nothing to the assistant. `Memory`, `Search`, `Stats` and `Sync` have none of them. Claude Code before 2.1.346 gets the same layout with framed buttons.

### Usage bars

Between the last section and the commands, under a dim rule of their own, `Overview` draws up to three bars:

| Bar | Shows |
|---|---|
| `context` | How full the context window is, as the status line reports it, and the tokens used of the window: `46% · 457k of 1.0M` |
| `5h` | How much of the account's 5-hour limit is used, and the time until it resets: `27% · resets in 3h` |
| `7d` | The same for the 7-day limit |

The time left is rounded down: minutes under an hour, hours under 48 hours, then days. Up to 50% a bar has its own colour (green, blue, purple); as it fills, the colour shifts through yellow at 75% to red at 95% and above.

A bar with no reading is left out: all three before the first response of a session, `context` until the next response after a `/clear`, `/resume` or compaction, `5h` and `7d` without a subscription, and a limit whose reset time has passed since it was read. With no bar there is no second rule. Claude Code reports these figures to the panel; it makes no request of its own for them. The bars need Claude Code 2.1.355 or later.

The line bar and the `Memory`, `Search`, `Stats` and `Sync` views have no bars.

### Tokens used

Under the memory counts, set off by one blank line and with no heading of their own, three rows:

```
today   1.2M in · 38k out
7 days  6.4M in · 210k out
30 days 24M in · 902k out
```

They count the tokens of all the harnesses total-recall imports usage from, as of the last import: today is since local midnight, the other two roll back from now, and `in` includes cache writes and reads. A figure nothing counted is a dash (`—`), never 0, and the rows are left out when usage was never counted.

The first time the sidebar opens it shows a short card instead, until you press `Got it`.

## Running (desktop)

In the Claude desktop app's Code tab, `Overview` has a `RUNNING` section directly above TASKS. It lists the session's subagents, teammates and background tasks together. It needs Claude Code 2.1.355 or later. The terminal sidebar, the line bar and the `Memory`, `Search`, `Stats` and `Sync` views have no such section. With nothing to list it is absent. No row can be pressed, and nothing from it is added to the conversation.

```
running* shell Watch the tests
running general-purpose Review the parser
  done Explore Find the callers
* as of the last turn's end
```

Busy rows (`pending`, `running`, `waiting`) come first, then the rest, each group newest first. An agent's children are sorted the same way under it, and an agent with a busy agent under it counts as busy. An agent's age is its start time in Claude Code's list (without one, the one the panel saw later is the newer). Claude Code gives no start time for a background task, so its age counts from when the panel first saw it, which is at a turn's end: it can sort above an agent started during that turn.

The status word is coloured, in the theme's colours: orange while busy, green for `done`, red for `failed`, and dim for `idle`, `stopped` and `ended`.

An agent's row is its status, type and description. An agent started by another agent is drawn under it, two spaces further in for each level; when the parent is not listed, it is drawn at the left. A background task's row is its status with `*`, type and description. Each row is one line, cut to the pane's width.

The two kinds are not equally fresh:

- **Agents** are read from Claude Code's agent list when the session starts, when an agent is started, at the start and end of each turn (an agent's too), on each prompt, about a second after `/clear` or `/resume`, and when the sidebar comes to be shown (opened, chosen again, or a desktop app attaching). While an agent is busy they are also read every 5 seconds, and while one is `idle` about once a minute. They are read only while the sidebar is shown on the desktop. A read that fails, or has not answered in 10 seconds, leaves the list as it was.
- **Background tasks** are what Claude Code reported when a turn last ended, the main conversation's or an agent's. That is what `*` and the footnote `* as of the last turn's end` mean: a task may have finished since. The list is replaced whole each time.

| Status | Meaning |
|---|---|
| `pending`, `running`, `waiting` | Busy |
| `idle` | Still there, not working, such as a teammate between jobs. Not counted as running |
| `done` | Finished |
| `failed` | Ended in an error or a refusal |
| `stopped` | Stopped or interrupted |
| `ended` | Gone from Claude Code's list with no word of how it ended. It may or may not have succeeded |

A background task's status is the one Claude Code gave it. Agent tasks (`subagent`, `teammate`) are left out of the background rows, since the agent rows cover them. The heading says `<n> running`, counting the busy agents and the background tasks, with a `*` when a background task is among them; with nothing to count it says nothing.

What stays and what drops:

- A finished, stopped or failed agent stays until your next prompt, even after Claude Code has dropped it from its own list. A prompt is one you type or send; a task notification, a scheduled trigger, a message from another agent or a plugin's prompt drops nothing.
- A dropped agent that starts working again is listed again.
- `/clear`, `/resume` and a reload of the panel empty the section. Agents that had already ended are not listed at the next read, nor are those that ended while the sidebar was not shown (off, the line bar, or no desktop app). An agent that started and ended between two reads is missed only if Claude Code has already dropped it by the next read.
- At most 8 rows. Busy rows, and the agents above them, are kept first; the rest fill what is left from the top of the list. What does not fit is counted in `+<n> more`.

## Tasks

The panel shows the tasks of Claude Code's own task tools (`TaskCreate`, `TaskUpdate`, `TodoWrite`). Some sessions have none of those, so total-recall offers [`task_create`, `task_update` and `task_list`](tools.md), and a short instruction at session start tells the model to use them for work of several steps when it has no task tool of its own.

A finished task is neither listed nor counted, here or in the line bar (`tasks 3 open`). The panel only mirrors calls; you can ask the model to add or update a task. total-recall's own list lives in the server's memory, holds at most 50 unfinished tasks and is shared with subagents:

- `/clear`, `/resume` and `Clear` empty the panel's view, not the server's list. The list comes back with the next `task_update` or `task_list`, or with the next `task_create` while a task in it is unfinished.
- When every task is completed, the next `task_create` starts a new list.
- A finished task takes no room: when a new task needs it, the oldest finished one is dropped.
- An answer from total-recall's tools replaces everything in `TASKS`, tasks of Claude Code's own tools included. Use one set or the other in a session.
- The list is gone when the server stops.

## Issues

In a repository whose `origin` is on github.com, the sidebar lists its five most recently updated open issues (pull requests are in [their own section](#pull-requests)) after MEMORY. Each line is a link: click it and that issue's page opens. In Claude Code's fullscreen layout a plain click opens a link (observed on 2.1.350 on macOS); per Claude Code's API, a terminal without hyperlink support draws the title and then the address dimmed (read from the API, not observed here). A title is shown as one plain line, cut to the pane's width. When the repository has more open issues than the five listed, the last line is `+<n> more on GitHub`, a link to the repository's issues page; it uses the total GitHub reports in the same answer, so it costs no further request, and it is absent when the list holds every open issue or the total is not known.

The panel reads the issues about every 10 minutes, and only while the sidebar is your choice and docked (a docked sidebar hidden behind another plugin's tab counts): the line bar and `off` read nothing. When `gh` is installed and signed in, the list is read through `gh api graphql --hostname github.com` as you (with two `gh` accounts, the active one is used), public repositories included, and each row starts with a [status mark](#status-marks). Otherwise the list is read without a login, with `gh api` for a repository GitHub does not show that way; rows then have no mark, except a draft pull request's 📝. In every other case that gives nothing, such as no GitHub `origin`, no open issues or a failed request, the section is absent and the rest of the panel is unchanged. A failed read is not retried sooner than 10 minutes later. After a move to another directory the new repository is read as soon as a read in progress ends. Turning the option off hides the section at once. The titles are shown to you and never sent to the model.

To turn it off, set the plugin's `issues` option to false (`claude plugin configure total-recall`, or the plugin's options in Claude Code's settings), or set `TOTAL_RECALL_NO_UPDATE_CHECK` or `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` to a value that is not empty, `0` or `false`. The `updates.check` setting does not apply, because the engine does not make this request. What is sent, and to whom: [PRIVACY.md](../PRIVACY.md).

## Pull requests

In a repository whose `origin` is on github.com, the sidebar lists its five most recently updated open pull requests in a PRS section after ISSUES (after MEMORY when there are no issues, and always before TASKS). A draft is marked 📝, as in `📝 #23 Add the thing`, the mark placed before the number so that a long title never cuts it off. Each line is a link to that pull request's page, drawn as one plain line cut to the pane's width, as in [Issues](#issues). When there are more open pull requests than the five listed, the last line is `+<n> more on GitHub`, a link to the repository's pull requests page; it uses the total GitHub reports in the same answer, so it costs no further request, and it is absent when the list holds every open pull request or the total is not known. Closed and merged pull requests are not listed, and neither are reviewer names or check names.

The panel reads the pull requests the same way as the issues and on a clock of its own: about every 10 minutes, with a request of its own, only while the sidebar is your choice and docked, through `gh` first, and with the section absent whenever there is nothing to show. A slow or failing read of the issues never holds back the pull requests, and the other way round. A repository with no open pull requests shows no PRS section, not an empty one.

To turn it off, set the plugin's `pullRequests` option to false (`claude plugin configure total-recall`, or the plugin's options in Claude Code's settings); the `issues` option does not affect it, and it does not affect the issues. `TOTAL_RECALL_NO_UPDATE_CHECK` or `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` set to a value that is not empty, `0` or `false` turns off both lists. The `updates.check` setting does not apply, because the engine does not make these requests. What is sent, and to whom: [PRIVACY.md](../PRIVACY.md).

## Status marks

With `gh` signed in, each pull request row starts with one mark, the first that applies:

| Mark | Meaning |
|---|---|
| 📝 | draft |
| ❌ | checks failed |
| 💥 | merge conflict (not shown while GitHub is still working it out) |
| 🔁 | changes requested |
| 🟠 | checks running |
| ✅ | approved |
| 👀 | waiting for review |

Only reviews by people with write access count. When the repository requires reviews, ✅ needs GitHub's own approved decision.

Each issue row starts with 🔗 when an open pull request will close it, else 👤 when it has an assignee, else ⚪.

The marks are as old as the list, so up to about 10 minutes: 🟠 can stay after checks finish.

## The Memory view

In a terminal and in the desktop app's Code tab the sidebar has tabs at its top: `Overview`, the sidebar described above, which is shown first; `Memory`, which lists what this session worked with; [`Search`](#the-search-view) (desktop app only, from Claude Code 2.1.355); [`Stats`](#the-stats-view); and [`Sync`](#the-sync-view) (from Claude Code 2.1.355). The tab of the view you are on is highlighted (from Claude Code 2.1.346). `Memory` has none of the [command buttons](#buttons-with-the-view-tabs). With a terminal and the desktop app on one session they share the selected tab, so a tab pressed in one changes the other. Resizing the sidebar keeps the tab and the open memory.

| List | What it holds |
|---|---|
| RECALLED THIS SESSION | What memory and knowledge searches returned, and memories read by id |
| STORED THIS SESSION | What was stored or extracted |
| PINNED | Every pinned memory of every project. The heading counts them (`PINNED (4)`, and `PINNED (200+)` at the most that is read). A memory of a project has the project's name on a dim line under it; a global one has none |

- Calls of the assistant and of its subagents count, newest first. An entry recalled or stored again moves to the top, and a deleted one leaves the lists. An update of an entry's text rewrites its line where it stands, and opening a row brings its line up to date too.
- Each list shows at most 20 entries, each one line of its text marked `›` and cut to about the pane's width (in a terminal, its columns; in the desktop app a quarter more characters than the columns it reports, for its proportional font; at most 70), and says how many are not shown (`20 of 200 or more shown` from 200 on).
- Press a row to read its whole text as it is stored now, and press it again to close it. One row is open at a time. It closes by itself when the assistant updates or deletes that memory. An entry that is gone says `no longer stored` and leaves the lists.
- `/clear`, `/resume` and a reload of the panel empty the session's two lists and bring `Overview` back.
- The pinned list is read from the server when you press `Memory` (press it again to read it anew), when the sidebar opens, and at the end of a turn in which a memory was pinned, unpinned, moved, updated, deleted, imported or stored pinned, by the assistant or a subagent. It is read only while `Memory` is shown (or [`Search`](#the-search-view) with a memory among its results, or [`Stats`](#the-stats-view) with a scan's result) and the sidebar is placed; a read that was left out is made within a minute of the sidebar being placed again. At most 200 pins are read.
- When the list cannot be read it says `the pinned list could not be read`, or `the pinned list is not available here` when the server cannot be reached; it never says `nothing pinned` for either.
- When the storage fell back to another store at the start (`sqlite (cortex failed)`), the pinned list is not read, and the view says that it and the actions are not available.

Under the whole text of a memory are its buttons. Knowledge entries have none, and neither has anything when the storage fell back.

| Button | What it does |
|---|---|
| `Pin` | Pins the memory. One that belongs to a project stays with it and applies there; one without a project applies everywhere. `too long to pin` means that it is over the limit for hot entries |
| `Unpin` | Takes the pin away. The memory stays, in the hot tier |
| `Forget` | Asks first: the button becomes `Confirm forget`, and only pressing that deletes the memory, permanently. A press on `Confirm forget` within half a second of `Forget`, or of an earlier such press, counts as part of a double click and does nothing. Closing the row, opening another, leaving the view, closing the sidebar or pressing `Pin` or `Unpin` takes the question back |

- `Confirm forget on every machine` is what the button says when the memory is, or may be, shared: on a machine joined to git sync, with a Cortex backend, with the shared `postgres` storage, and when the panel does not know. With git sync the delete reaches the other machines with the next syncs.
- `Pin` and `Unpin` are there once the pinned list has been read. After one of them neither does anything until the list has been read again; if that read never ends, `/clear` gives it up.
- One change is made at a time: until it has ended the buttons do nothing. A change that never finishes keeps them blocked, also over `/clear`, until the panel is reloaded or the session is restarted.
- A change that did not happen leaves the row as it was and says `could not pin`, `could not unpin` or `could not forget`, with `(not available here)` when the server or the tool could not be reached.

Limits: an answer so large that Claude Code sets it aside in a file is not listed. A text over 90,000 characters cannot be shown, and the row says `could not show this memory`. With a Cortex backend, knowledge results come from the remote server and cannot be opened here.

In a terminal too narrow for `Confirm forget on every machine`, the panel says `Deletes on every machine.` above a shorter `Confirm forget`.

## The Search view

The `Search` tab, between `Memory` and `Stats`, searches stored memories, the knowledge base and past sessions. It is in the desktop app only, and needs Claude Code 2.1.355 or later. A terminal has no `Search` tab; while a desktop on the same session is on `Search`, the terminal shows `Overview`.

From top to bottom it has a choice (`Memories`, which is chosen first, `Knowledge` or `Past sessions`), a text field and the results. Type a query and press Enter. Nothing is searched while you type, and an empty or blank field searches nothing. Changing the choice after a search searches for the same text again. A new search replaces one still out, whose answer is dropped.

At most 10 results are listed, the best first. Each is one line of its text, cut to the pane, with a dim line under it: the project of a memory (`global` for none), the source of a knowledge entry, or the project and date of a past session. Press a result to read it, and press it again to close it. One is open at a time.

| Result | What opens |
|---|---|
| Memory | The whole text as it is stored now, with `Pin` or `Unpin` and `Forget`, which work as in the [Memory view](#the-memory-view), including the second press on `Confirm forget` |
| Knowledge | The whole text, with no buttons. A result from the remote Cortex knowledge base shows the text the search returned, ending in `cut` when that was shortened |
| Past session | The matching passage the search returned, with its date and project, and no buttons |

In place of results the view says `searching…`, `nothing found`, `search failed`, `not available here` (the server cannot be reached or has no `panel_search` tool) or, for past sessions, what total-recall says when the [transcript archive](transcripts.md) is off, not set up or empty. A result that turns out to be deleted says `no longer stored` and leaves the list; a result the assistant deletes leaves it too, and one it updates has its line rewritten.

Searching memories and knowledge only reads: no access count or last-access time changes, and nothing is recorded in the retrieval metrics or queued for sync. (With a Cortex backend a knowledge search reaches the Cortex server, which may record it.) Searching past sessions records nothing either, though the current session is brought into the archive first, as for any transcript search. It adds nothing to what the model is given, submits no prompt and changes no count on `Overview`.

The query, the choice and the results are kept while you move between views, and dropped on `/clear`, `/resume` and a reload of the panel.

With the `postgres` storage there is no `Past sessions`. When the storage fell back to another store at the start, the view says `search is not available` and has no field.

## The Stats view

The `Stats` tab shows how total-recall is used and which memories look like duplicates of each other.

| Section | What it shows |
|---|---|
| STORAGE | The size of the database, with its write-ahead log, and of the data folder (all files under it, links not followed) |
| LAST 14 DAYS | Two sparklines with their totals: `stored`, the memories created each day that are still stored, and `searched`, the assistant's memory and knowledge searches each day. Each line is scaled to its own busiest day; a day with any is taller than a day with none |
| PAYOFF | How often what the assistant's searches found was used, `used in 40% of 30 searches (7 days)`, then how many warm memories no search has returned: `110 of 145 warm memories never recalled`. Only scored searches count, those marked used or unused, or left unmarked for an hour (which counts as not used). With none it says `no scored searches in the last 7 days` |
| NEAR-DUPLICATES | The `Look for duplicates` button, and what the last look found |

The figures are of all projects. A section with nothing to show says `not available here`, also with `postgres` storage.

The sizes, the sparklines and the never-recalled count come from the engine's `panel stats` command, which only reads. It runs when you press `Stats` and then at the end of a turn or once a minute, only while the view is shown and the sidebar is placed, and at most once in five minutes. A read that fails keeps the last figures, and pressing `Stats` tries again.

The recall figures are read when you press `Stats` (press it again to read them anew), at the end of each turn and once a minute, only while the view is shown and the sidebar is placed. `could not read the recall figures` means that the report failed. A read that has not answered in five minutes is given up: the view keeps what it had, and the next read tries again.

**Looking for duplicates**

- It runs only when you press the button, because it embeds the memories again. It checks at most 200 hot and warm memories and says how many it checked: `checked 200 of 512 hot and warm memories · 3m ago`. The rest were not looked at.
- **Other calls wait for it.** The server answers one call at a time, so the assistant's own memory searches and stores wait until the look has ended.
- **With a remote embedding provider** (`openai`, `bedrock`) a press sends the texts of those memories to that service, and may take longer.
- Duplicates are looked for within each tier: a hot copy and a warm copy of one text are not grouped.
- At most 10 groups are listed, with 5 memories each, and the rest are counted (`+2 not shown`). A pinned memory has `pinned` on a dim line under it; `pins are not marked` means that the pinned list has not been, or could not be, read.
- Press a memory to read its whole text as it is stored now, with its project. `Forget` works as in [`Memory`](#the-memory-view), with the same second press on `Confirm forget`. There is no `Pin` or `Unpin`. A forgotten memory leaves its group, and a group left with one memory goes. When the last group has gone the view says `none left among those checked`; `none found among those checked` means that the look found none.
- The result stays until you look again, or until `/clear`, `/resume` or a reload of the panel, which also give up a look that has not ended. What another session, the command line or a sync deleted meanwhile is still listed; opening it says `no longer stored`.
- `could not look for duplicates` means that the look failed. Press the button to try again.

**Where it is not available.** With the `postgres` storage, and when the storage fell back to another store at the start, RECALL and NEAR-DUPLICATES say `not available here`, as they do when the server cannot be reached or lacks the tool. While stored memories wait to be re-embedded after a change of the embedding model, NEAR-DUPLICATES says so and has no button, and an earlier result is dropped: look again once they are re-embedded.

## The Sync view

The `Sync` tab, after `Stats`, shows how [git sync](configuration.md) and the [transcript archive](transcripts.md) are doing, runs a sync, [starts, joins and leaves git sync](#starting-joining-and-leaving), [answers what sync holds for you](#answering-what-waits), and does the [archive's everyday upkeep](#archive-upkeep). It is in a terminal and in the desktop app, and needs Claude Code 2.1.355 or later.

**GIT SYNC**

| State | What is shown |
|---|---|
| joined | At the right of the heading the age of the last successful sync (`synced 4m`) or `not synced yet`; then `last try failed` when it did, the repository and branch, `<n> waiting for you` (pins, conflicts and held deletions) and `<n> held back` when above 0, `Sync now` and [`Leave`](#starting-joining-and-leaving); under the section, [what waits](#answering-what-waits) |
| not joined | `not joined on this machine` and the repository when known. Desktop app: one line on what sync does, the [address field](#starting-joining-and-leaving), `Join`, `Start new (empty repository)` and `Leave`. Terminal: the command `total-recall sync join <address>` and `Leave` |
| not set up | One line on what sync does. Desktop app: the [address field](#starting-joining-and-leaving), `Join` and `Start new (empty repository)`. Terminal: the commands `total-recall sync join <address>` and, for an empty repository, `total-recall sync init --url <address>` |
| cannot run | `sync cannot run here`, the reason (no usable repository address or branch, no `git`, or a `git` older than 2.28) and [`Leave`](#starting-joining-and-leaving) |
| `postgres` or `cortex` storage | `git sync is not available with <storage> storage` |

**TRANSCRIPTS**

| Archive | What is shown |
|---|---|
| off | `off`, what it would store (your prompts and the replies, on this machine only, never synced), what is already stored when there is some, and the command `total-recall transcripts enable` |
| on | `on`, the sessions and chunks stored, how many wait for embedding or could not be embedded when above 0, whether the embedder is ready or search is by words only and why, the last embed run, [the upkeep buttons](#archive-upkeep), and commands for a terminal |
| not counted | `on` or `off`, and why there are no figures: `nothing stored yet`, `not counted: needs an upgrade` or `not counted: could not be read` |
| `postgres` storage | `not available with postgres storage` |

The commands shown are for a terminal; `<address>` stands for your repository's address. On a plugin install `total-recall` is not on your PATH, and the line under them says to ask Claude for the command. A part the engine could not read says `unknown`, and a value it could not read is left out. No session is shown, no memory or review item outside [what waits](#answering-what-waits), and no error's text of a sync: `total-recall sync status` prints that.

**When it reads.** When you press `Sync`, when the sidebar opens with the tab selected, at the end of a turn, once a minute, and after a sync, an [archive job](#archive-upkeep) or `Turn off` of the panel's, only while the view is shown and the sidebar is placed, one read at a time. Before the first answer the view says `reading…`. A read that fails keeps what was shown; with nothing to keep the view says `could not read the sync state`. [What waits](#answering-what-waits) is read less often. An engine that lacks the command reads `not available here`. What was read is dropped on `/clear`, `/resume` and a reload of the panel.

### Starting, joining and leaving

In the desktop app, a machine that is not set up or not joined has an address field with `Join` and `Start new (empty repository)` under it. A terminal has no field and no such buttons (a text field does not work right in one) and shows the commands. `Leave` is in both.

- `Join` (or Enter in the field) runs `sync join <address> --no-sync`, and `Start new` runs `sync init --url <address> --no-sync`, with what the field holds. `--no-sync` leaves out the command's own first sync, as the panel syncs itself after a join or start that worked, unless the conversation was cleared or resumed meanwhile; then use `Sync now`. An empty or blank field does nothing. There is no branch field: use `sync join <address> --branch <name>` in a terminal.
- On a machine that is not joined, the field starts with the repository it knows, unless what is shown of that address contains `***` or is 500 characters or longer, when it may not be the whole address.
- `Leave` asks a second time: the button becomes `Confirm leave`, under `memories and the repository are kept`, and only that runs `sync leave`. A press on it within half a second of the press before does nothing. Changing the view, closing the sidebar or starting a sync takes the question back.
- While one runs the section says `joining…`, `starting…` or `leaving…` and has none of these buttons. One join, start, leave or sync of the panel's runs at a time; an [archive job](#archive-upkeep) and `Turn off` are apart from it, so neither holds up the other. A run that has not ended after ten minutes is given up and shown as `did not finish`.
- After a join or a start the section says `joined` or `started`, then `keep the repository private: it holds your memories in plain text` (the engine's other notices, such as that it could not check the repository, are not shown), and the panel at once runs the same sync as `Sync now`, which says how it ended (not after a `/clear` or `/resume` during the run). After a leave it says `left git sync`. The engine's `note:` lines are shown.
- A refusal is shown as the engine gave it, its name, its text and its `note:` lines, as plain text with control and direction characters removed. `that is not a repository address` means the command did not accept what was typed, and `it failed` that it failed without a refusal line.
- What was said stays until the next join, start or leave, `/clear`, `/resume` or a reload of the panel. A sync (`Sync now`) also takes away what a run that did not work said; what a join or a start that worked said stays through it. The field keeps the address after a run that did not work.
- After any of the three, however it ended, the tab and the status are read again, and once more 15 seconds later, when the server has followed.

A running session needs no restart: its server [follows the settings](configuration.md) and starts or stops background sync within about 10 seconds.

**The address.** What you type is kept in the panel's memory and handed to the engine's command; the engine saves it in `config.toml`. The panel never logs it or the refusal text, and nothing of either is sent to the assistant.

### Answering what waits

On a machine joined to git sync, what it holds for you is listed under GIT SYNC: `WAITING FOR YOU (n)` (new pins, edits of pinned memories, conflicts and held deletions), then `HELD BACK (n)` (memories not synced). With nothing waiting neither heading is there, and a list that could not be read says `could not read what is waiting`. Each line is a kind (`New pin`, `Pinned edit`, `Conflict`, `Held deletion`, or for a held-back memory `Looks like a secret` or the reason) and the start of the text. A heading shows 50 rows, with `Back` and `More` when there are more.

Press a row to read what is held, in full and labelled by where each text comes from, and press it again to close it. One row is open at a time.

| Item | Buttons | Asks a second time |
|---|---|---|
| New pin | `Approve`, `Decline` | no |
| Pinned edit | `Approve`, `Decline` | `Decline` |
| Conflict | `Keep current`, `Use loser <n>` | `Use loser <n>` |
| Held deletion | `Delete`, `Restore` | both |
| Held back, looks like a secret | `Unblock` | yes |
| Held back for another reason | none; a line says what would fix it | |

The second press is on another button, such as `Confirm delete`, under a line saying what will happen; one within half a second of the first press does nothing. For `Delete` and `Restore` that line depends on where the memory was deleted:

| Deletion made | `Delete` | `Restore` |
|---|---|---|
| on this machine | Deletes it from the repository and your other machines | Brings it back on this machine, not pinned; nothing new is published. If it was pinned in the repository, it then waits as a new pin |
| on another machine | Deletes it here | Keeps it and publishes it again |

`Decline` of a pinned edit and `Use loser <n>` replace the other change in the repository and on your other machines where the memory is not pinned; where it is pinned, it is held there as an edit. After `Unblock` the memory is published, and the release holds [on this machine only](configuration.md). A deletion you accepted that is still to be sent stays listed as `accepted, removed at the next sync`, is not counted and has no button.

Each answer runs the same `total-recall sync review` or `sync unblock` command you could type. What it leaves to be sent goes with the next sync; no answer starts one. While it is out the row says `working…`, and any other row you open says `another answer is running` and has no button. When it works the row closes; when it is refused, for example because the item changed since it was shown, the reason appears under the row and you answer again; when it does not finish, or fails without saying why, the row says `the answer may not have happened`. A failed answer's reason stays under its row until you press an answer button there again or the row leaves the list; if the row is not open when the answer fails, a toast says so. In every case the list is read again.

Some rows cannot be answered here, and say why:

- a held-back memory since deleted here (`deleted here`), or anything that `cannot be read here`;
- a suspected secret whose text the panel cannot show as it is (hidden characters, or too long): the command `sync unblock <id>` is shown instead;
- a review item too long to show: the command `sync review show <id>`;
- a conflict whose memory was deleted here (`deleted here: answer the held deletion first`);
- an id that starts with `-`.

Merging a conflict by hand, and answering every item at once, stay on the [command line](configuration.md).

The list is read when you select `Sync`, when the sidebar opens on it, when the waiting or held-back count changes, after an answer and after a sync of the panel's, only while the view is shown and the sidebar is placed. An item is read when you open it. If the engine is too old to give the list, GIT SYNC shows the counts alone, and once that is known `Review` asks the assistant instead.

**Sync now** runs the same sync as the `Sync` command on `Overview`, never two at once, and not while a [join, start or leave](#starting-joining-and-leaving) is out. While it is out the section says `syncing…` and has no button. When it ends the panel says how, as a toast and as a line in the section that stays until the next run, `/clear`, `/resume` or a reload.

The view differs from `total-recall sync status` in two cases: after the repository was recreated it says not joined, where `sync status` may still print `joined`; and with a `git` older than 2.28 it says sync cannot run.

### Archive upkeep

While the archive is on, TRANSCRIPTS has up to three buttons:

| Button | What it does |
|---|---|
| `Backfill` | Runs `total-recall transcripts backfill`: stores your past sessions, then embeds what waits |
| `Embed` | Runs `total-recall transcripts embed`: embeds what waits |
| `Turn off` | Runs `total-recall transcripts disable`. What is stored is kept. It needs a second press, half a second or more after the first; changing the view or closing the sidebar takes the first press back |

With nothing stored yet (`nothing stored yet`), or when the archive could not be read, only `Turn off` is there.

**While a job runs** the section says `backfilling…` or `embedding…` with the latest progress (`backfilling… 150/412 sessions`, `embedding… embedded 40 of 178`), and `Backfill` and `Embed` are gone: the panel runs one of them at a time. It has no time limit and does not hold up a sync, a [join, start or leave](#starting-joining-and-leaving), or an answer, nor do those hold it up. `Turn off` stays, and does not stop the job. When it ends the panel says how, as a toast and as a line that stays until the next job, `/clear`, `/resume` or a reload.

| Line | What it means |
|---|---|
| `embedding is already running` | An embed run started elsewhere, such as the one at a session's start, is active. `Embed` is not offered; `Backfill` is, and stores sessions but leaves the embedding to that run |
| `backfill did not finish; run it again` | The command ended without saying how |
| `the last backfill was cut off; press Backfill to continue` | The panel was reloaded while the job ran, which ends it |
| `did not fully turn off; press Turn off again` | `Turn off` failed and the archive is still on |
| `off; the next engine start finishes turning it off` | `Turn off` failed after the setting was changed |

Either `Turn off` line goes once the archive is later turned on or off some other way, such as with `disable` in a terminal.

A job goes on over `/clear` and `/resume`, and ends with the session or a reload of the panel. Running it again goes on where it stopped: sessions that have not changed are skipped.

Under the buttons are the commands that stay in a terminal: [`transcripts prune`, `transcripts forget` and `transcripts embed --rebuild`](transcripts.md). So does turning the archive on.

## The line bar

```
● total-recall · 3 pins ~69 tok · searches 14 · stored 3 · tasks 3 open     Sidebar  Hide
```

When something needs attention, `! 2 need attention` takes the place of the pin part.

## Needs attention

| Row | What it means |
|---|---|
| `storage fell back to sqlite` | The configured backend failed when the session started, or git sync could not run after its settings changed |
| `embeddings out of date` | Stored memories were embedded by another model than the configured one |
| `retrieval quality dropped` | Retrieval misses or latency rose after a settings change (the [`[regression]` settings](configuration.md)) |
| `startup self-test failed` | The bundled retrieval smoke test did not pass |
| `sync stopped on this machine` | `Join` in the [`Sync` view](#starting-joining-and-leaving) or run `sync join` to resume |
| `<n> sync items to review` | The `Review` button selects the [`Sync`](#answering-what-waits) tab. Where there is no such tab, it asks the assistant to list them, and the assistant answers none without your say-so |
| `<n> memories held back` | Entries not synced, usually because they look like they hold a secret. They are listed in the [`Sync`](#answering-what-waits) view and by `total-recall sync status`. The row has no button on purpose |
| `sync failing for <n> days`, `sync has never succeeded`, `no sync for <n> days` | Run `total-recall sync status` for the error |
| `<version> is available` | A newer release exists. Update it in `/plugin`; `/total-recall:commands update` gives the steps. There is no button |

The fallback, retrieval and self-test rows come from the last `session_start` the panel saw, so they are absent if it saw none, for example after a reload. The self-test runs in the background, and a failure is in the next `session_start` after it, once.

**The storage name** in the status line can change while a session runs, because the server follows [git sync being turned on or off](configuration.md), whether from the panel, a terminal, a hand edit or another session. Where the server runs on local storage, each time the panel reads its status it also asks the server's `status` tool for the name, and uses it in the sidebar, the line bar and `Memory`, the `(git failed)` form and its warning included. If that call fails, the name held before stays.

## Buttons and what they send

`Compact`, and `Review` where there is no [`Sync`](#answering-what-waits) tab, submit a fixed prompt to the assistant. Nothing else the panel does reaches the model, and no prompt carries text from a memory, a sync repository or a release. `Sync` (`Sync now` on `Overview` with the view tabs, and in the [Sync view](#the-sync-view)) runs one sync in the background and says how it ended. `Clear` empties the panel's view of the tasks. `Bar`, `Hide`, `Sidebar` and `Got it` only change what is shown. `Overview`, `Memory`, `Search` (and Enter in its field), `Stats`, the `Sync` tab, a row under it and `Look for duplicates` only read. In the `Sync` view, [`Join`, `Start new` and `Confirm leave`](#starting-joining-and-leaving) change the git sync settings and the store, without the assistant, and a join or start then syncs. In the [`Sync` view](#answering-what-waits), `Approve`, `Decline`, `Keep current`, `Use loser`, `Delete`, `Restore` and `Unblock` change the store or what sync will send, again without the assistant; so do [`Backfill`, `Embed` and `Turn off`](#archive-upkeep) with the transcript archive. In the [Memory](#the-memory-view) and [Search](#the-search-view) views, `Pin`, `Unpin` and `Confirm forget` (the last also in the [Stats view](#the-stats-view)) change the store directly, without the assistant: it is not told, and what it has already read stays in the conversation.

## What it runs

The panel runs the plugin's own engine as `panel status --json`, which only reads: it changes no data, makes no network request and never downloads the engine. It asks at session start, on each prompt and at the end of each turn, at most once a minute, and about every five minutes while the sidebar is on screen. When the panel is off it does not run at all, apart from `/total-recall-panel status` when you type it.

[`Stats`](#the-stats-view) runs a second command, `panel stats --json`, which reads the sizes of the database and the data folder, and counts memories and searches by day. It only reads and makes no network request.

The engine also has `panel pins` and `panel show <id>`, which print the pinned entries and one entry in full. They only read, and this panel does not use them.

The [`Sync` view](#the-sync-view) runs `panel sync --json`, which reads the sync and archive settings and counts. It writes nothing and makes no network request. [What waits](#answering-what-waits) is read with `panel review --json` and `panel review show <id> --json`, which also write nothing and make no network request. The answers run `sync review approve|decline|keep|swap|accept|restore` and `sync unblock`. `Sync now` runs `sync now`, which does talk to your repository. [`Backfill` and `Embed`](#archive-upkeep) run `transcripts backfill --progress json` and `transcripts embed --progress json`, which send text to an embedding provider only if you [allowed that](transcripts.md#the-remote-embedding-rule), and `Turn off` runs `transcripts disable`. [`Join`, `Start new` and `Leave`](#starting-joining-and-leaving) run `sync join <address> --no-sync`, `sync init --url <address> --no-sync` and `sync leave`; a join and a start talk to the repository too.

For [RUNNING](#running-desktop) it also asks Claude Code's own agent list, which makes no network request.

Pressing a row of the [Memory view](#the-memory-view) or a duplicate of the [Stats view](#the-stats-view) calls the `memory_get` tool of the session's own total-recall server, and its pinned list is read with `memory_list`, 20 at a time. `Pin`, `Unpin` and `Confirm forget` call `memory_pin`, `memory_unpin` and `memory_delete` with the memory's id alone. `Stats` reads its recall figures with `eval_report`, and `Look for duplicates` calls `insights`. The [Search view](#the-search-view) calls `panel_search` (memories and knowledge) or `transcript_search` (past sessions), and opens a memory or local knowledge result with `memory_get`. Where the server runs on local storage, the panel also calls its `status` tool for the [storage name](#needs-attention), each time it reads its own status. The panel makes these calls itself: the model does not see them, and they add nothing to the counts or the lists.

The [issues list](#issues) and the [pull requests list](#pull-requests) are read by the panel itself and not by the engine, so the statement above does not cover them: for each the panel runs `git remote get-url origin` from the plugin's directory and reads the list from GitHub, through `gh` with your login when it is signed in, else by a request without one, as [PRIVACY.md](../PRIVACY.md) describes. It writes nothing to the database.

## Known limits

- With another plugin's pane docked, the sidebar may not open by itself and the bar may offer no `Sidebar` button. `/total-recall-panel sidebar` still works.
- If the total-recall pane is behind another plugin's tab and the terminal is narrowed below 110 columns, neither the bar nor the sidebar shows until you click the total-recall tab.
- The agent list is given up after 10 seconds. `RUNNING` then keeps what it had until a later read answers.
- After `/clear` or `/resume` the agent list is read about a second later, once the next session has taken the old one's place.
- Agents that a workflow runs are not listed as agents, as Claude Code's agent list does not hold them. The workflow itself shows as a background task.
- The first-time card can appear again if the pane was placed automatically and another session had already shown it.
