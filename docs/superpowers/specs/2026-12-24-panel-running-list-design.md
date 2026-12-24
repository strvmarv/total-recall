# Desktop panel: running agents and background tasks (#289)

## Intent

From the desktop sidebar a person can see what else is at work in the session: subagents, teammates and
background tasks. Success: a started agent shows up and its end shows up without reopening the panel, and
nothing is added to the conversation.

## Goals

- One section, `RUNNING`, on the desktop `Overview` view, for agents and background tasks together.
- Agents show description, type and status; a nested agent shows under its parent.
- Background tasks show type, description and status, and are marked as of the last turn's end.
- A finished agent stays, as done or failed, until the person's next prompt.

## Non-goals

- The terminal sidebar and the line bar are unchanged.
- The `Now` view is unchanged.
- No press on a row: no stopping, messaging or opening an agent or task.
- Scheduled wakeups and crons (`session_crons`) are not listed.
- No new plugin setting: nothing here goes to the network.

## Anti-goals

- Anything added to the conversation, or any change to what a hook passes on.
- A background row that reads as live.
- The section growing without bound over a long session.

## Approaches

Placement, chosen by the person:

| Option | Trade-off |
|---|---|
| Two Overview sections | Live and end-of-turn data apart; `Overview` gets longest |
| A third tab | `Overview` stays short; activity is seen only after switching |
| **One merged section** (picked) | Shortest; each background row has to carry its own freshness mark |

For a finished agent the person picked "keep until my next prompt" over "keep all session" and "keep only
failures".

Keeping agents current (builder's call): events alone miss an agent that is killed or changes state between
them; a timer alone delays a new agent. Both are used: a read on events, and a short timer while an agent
is busy.

## Constraints

- Sources are Claude Code's mod API (read from the 2.1.355 type definitions, and probed in the desktop
  app: `2026-12-24-panel-running-list-notes.md`): `$.agent.list()` answers at any time with `id`, `description`, `type`, `status`
  (`pending`, `running`, `waiting`, `idle`, `completed`, `failed`, `killed`) and `parentId`. An ended
  agent stays listed only until the engine drops it (a teammate's within seconds, a subagent's later, a nested agent's at its turn end), and
  a workflow's agents are never listed. `background_tasks` (`id`, `type`, `status`, `description`) arrives only on
  `classic.Stop` and `classic.SubagentStop`, and lists what is in flight.
- The panel must keep working on every build it supports today. The section is gated on Claude Code
  2.1.355 or later, as the usage bars are; on older builds it is absent and nothing new is called. Agents
  and background tasks are shown independently: one source failing does not hide the other's rows.
- The mod API rules in `AGENTS.md` hold: an atom is read and written only in the file that declares it,
  no state is written while drawing, and tests run through `test:shim` and `claude plugin test`.

## Behaviour

### First step of the build: observe

Before the code that depends on them, the person runs a short probe in the desktop app (the builder
writes it and the steps, and stops until it is run). It checks that `$.agent.list()` answers, that
`agent.spawn` reaches the mod and the new agent is listed
right after it, whether a teammate is dropped before its end can be read, whether a woken agent reads as busy at its
`turn.start`, `classic.Stop` reaches the mod
with `background_tasks`, which `type` strings it uses, which
`origin.kind` a prompt typed in the app carries, and how long ended agents stay listed. Record what was
seen. If a source does not work there,
this design does not hold and goes back for approval.

### The panel's own record

The panel keeps each agent it has seen, updated from every read, so a finished agent stays listed after the
engine drops it, which for a nested agent is the moment its turn ends.

An agent's turn end (`turn.complete` with its `agentId`) says how that run finished: `answer` is `done`,
`aborted` is `stopped`, `refusal` and `error` are `failed`. A listed agent always shows the list's status.
An agent gone from the list shows what its last turn end said; with no turn end seen since it was last
busy, it shows `ended`, and is never shown as `done`.

### Rows

- Agent: status, type, description on one line, cut to the pane like other rows. Status words:
  `pending`, `running`, `waiting`, `idle`, `done` (`completed`), `failed`, `stopped` (`killed`), and `ended` (above). `done`, `stopped` and `failed` may also come from a
  turn end (above).
- A child is drawn under its parent, indented two spaces per level. A child whose parent is not listed
  is drawn at the top level.
- Background task: status with `*` after it, type, then description, so that cutting a long line can only
  cut the description. Descriptions are model-written text and are made one plain line before the cut. One
  footnote line, `* as of the last turn's end`,
  shown when such a row is listed or the heading note carries the mark.
- `background_tasks` entries of type `subagent` or `teammate` are left out: the agent list covers them.
- Order: agents as a tree, then background tasks.
- At most 8 rows, then `+<n> more`. Under the cap, live agents are kept first, then background tasks,
  then ended agents.
- Heading note: the number of busy agents plus background tasks, as `<n> running`, or `<n> running*` when it counts a background task; absent when 0.
- Busy means `pending`, `running` or `waiting`. Live means busy or `idle`: an idle teammate stays listed
  and is not dropped at a prompt, but is not counted as running.
- With nothing to list the section is absent.
- It sits directly above `TASKS`.

### What drops, and when

- A prompt the person sends (`origin.kind` `composer`, `sdk` or `bridge`, confirmed by the observation
  step) hides every agent that has ended by then. A task notification, a scheduled trigger, a peer
  message or a plugin's prompt hides nothing.
- A hidden agent that becomes live again is listed again.
- `/clear`, `/resume` and a load of the mod empty the record and the background list, and the first read
  after them hides the agents already ended. So does the first read after the panel was off, in the line
  bar, or without a desktop. A long quiet spell with the sidebar shown is not such a stretch.
- The background list is replaced whole by each `classic.Stop` or `classic.SubagentStop` that carries
  one. A hook without the field leaves it as it was.

### Freshness

- Agents are read at session start, on an agent spawn, on each turn's start and end (the main loop's and
  an agent's, so a woken or resumed agent is seen as busy), on each prompt, after `/clear` and `/resume`,
  and when the sidebar comes to be shown on the desktop: opened, chosen
  again after `line` or `off`, or a desktop app attaching.
- While the sidebar is shown on the desktop and a recorded agent is busy, they are also read every 5
  seconds. With no busy agent that timer does not run. While a
  recorded agent is `idle`, the panel's existing one-minute tick reads them too.
- A read that fails leaves the record as it was.
- Nothing is read while the panel is off, in the line bar, or for the terminal.

## Docs

`docs/panel.md` describes the section, the two freshnesses, what drops when, and the cap. The WHERE TO LOOK
rows for the panel in `AGENTS.md` are updated.

## Left to the builder

Module layout, names, how the hidden set is kept, and test design.
