# A desktop panel you can act in

## Goal

In Claude Desktop's Code tab, a person can see what total-recall did in the session and can find, correct and review memories from the panel, without asking the assistant or opening a terminal.

Why: the desktop sidebar (issue #274) shows counts only. To check or fix a memory, or to answer a sync review, a person has to leave what they are doing.

Success: each of the four jobs below can be done with the mouse in the docked pane, and nothing the person does there is counted as the assistant's behaviour.

Layout (chosen over "sidebar plus a full-window view"): the one docked pane gets a row of view buttons, `Overview`, `Now`, `Search`, `Reviews`, `Stats`. `Overview` is today's sidebar and is the view shown first. `Reviews` shows its count of waiting items.

## Non-goals

- A full-window view. It can be added later if the pane proves too small.
- The terminal. Its sidebar is unchanged, and the view buttons are drawn on the desktop surface only.
- Phone and VS Code.
- Editing a memory's text, importing, ingesting, or changing configuration from the panel.
- Showing anything from the panel to the model. No view adds to the model's context or submits a prompt that carries memory text.

## Shared decisions

- Builds on the desktop docking of pull request 275, which must be merged first.
- The panel reads and writes through total-recall's own MCP tools, called by the mod. It reads no database file. A part that needs something no tool gives adds it to the engine, with tests.
- A call the panel makes is never logged as the assistant's: it adds nothing to the metrics scored for the `assistant` source and nothing to the panel's own search and stored counts.
- Deleting is permanent, so a delete takes a second, confirming press on the same item. No action runs from drawing alone.
- Memory and knowledge text is shown as plain text, never as markdown, a link or a command, and is never written to the debug log.
- A view runs its calls only while it is the view shown and the pane is placed. A failed call says so in the view and leaves the rest of the panel working.
- Where a storage mode lacks a tool, the view says it is not available there and shows no dead button.
- The panel rule for Claude Code builds holds: an element or prop newer than the oldest supported mod build is guarded or not used.
- docs/panel.md and the panel row of AGENTS.md change with each part.
- Each part is checked live in the desktop app before its pull request, because tests only stand in for it.

## Breakdown

### Part 1: See and fix what this session used
Scope: the view buttons, with Overview unchanged, and the Now view: the memories the session recalled and stored (main conversation and subagents), and the pinned memories, each with Pin or Unpin and Forget. Knowledge results are listed without Pin and Forget. Starts empty after a reload of the panel and after /clear, and says so. Leaves searching, reviews and charts to the other parts.
Depends on: none
Done when: a memory recalled in a desktop session appears in Now, and pinning, unpinning and forgetting it there takes effect in the store.

### Part 2: Search memories, knowledge and past sessions
Scope: the Search view: one text field and a choice of memories, knowledge or past sessions; results with their text opened in place; Pin and Forget on memories. Includes the engine change that keeps a panel search out of the assistant's retrieval metrics. Past sessions say so when the transcript archive is off.
Depends on: Part 1
Done when: a search typed in the pane finds a stored memory, and an eval report afterwards is the same as before the search.

### Part 3: Answer sync reviews
Scope: the Reviews view for new pins from other machines, edits of pinned memories, conflicts (keep the current text or use another; merging by typing is left to the CLI) and held deletions, each answered by buttons, with the count on the view button. Includes the engine change that gives the review list in a machine-readable form. Refusals of the review commands are shown as they are answered.
Depends on: Part 1
Done when: every kind of waiting item except a typed merge can be read and answered in the pane, and the sync review list no longer holds it.

### Part 4: Stats
Scope: the Stats view: token use today, over 7 and over 30 days; how often recalled memories were used; memory counts by tier; and the near-duplicate count with a list of the groups. Read-only apart from Forget on a duplicate.
Depends on: Part 1
Done when: the figures match the usage and eval reports for the same windows, and a figure nothing counted is left out rather than shown as zero.

## Risks to settle in Part 1

- That the mod can call the plugin's own MCP server from a desktop session is read from the Claude Code mod types, not yet observed. Part 1 checks it before anything else is built on it.
- The pane has one scroll and little width. If a view does not fit, the part caps its list and says how many are not shown.
