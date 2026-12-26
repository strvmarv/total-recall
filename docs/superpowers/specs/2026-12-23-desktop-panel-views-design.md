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
- Putting what the panel shows into the conversation. Viewing and searching add no memory, knowledge or transcript text to what the model is given, and none of the new views submits a prompt. Pinning affects what is sent as pinning does elsewhere, and the Overview buttons behave as before.

## Shared decisions

- Builds on the desktop docking of pull request 275, which must be merged first.
- The panel reads and writes memories through total-recall's own MCP tools, called by the mod, and reads no database file. The one exception is sync reviews: they have no MCP tool, on purpose, so that the model cannot answer them, and the panel runs the engine's command line for them, as its Sync button does. A part that needs something neither gives adds it to the engine, with tests.
- A search made from the panel only reads: it records no retrieval event, queues nothing for sync, and touches no access count or last-access time, so browsing changes neither the metrics nor how memories are ranked, promoted or aged. Panel calls add nothing to the Overview's search and stored counts. After a panel write the panel reads its status again at once.
- Deleting is permanent, so a delete takes a second, confirming press on the same item, and where git sync is joined the confirm says the delete reaches other machines. No action runs from drawing alone, and no text can be forgotten before it can be read in full.
- Memory and knowledge text is shown as plain text, never as markdown, a link or a command, and is never written to the debug log.
- A view runs its calls only while it is the view shown and the pane is placed. A failed call says so in the view and leaves the rest of the panel working.
- Where a storage mode lacks a tool, or a tool would answer from another store than the configured one, the view says it is not available there and shows no dead button. In `postgres` mode that is so for the recall figures and near-duplicates in Stats, because those two reports read the local database.
- The panel rule for Claude Code builds holds: an element or prop newer than the oldest supported mod build is guarded or not used.
- docs/panel.md and the panel row of AGENTS.md change with each part.
- Each part is checked live in the desktop app before its pull request, because tests only stand in for it.

## Breakdown

### Part 1: See and fix what this session used
Scope: the view buttons `Overview` and `Now` (each later part adds its own button), with Overview unchanged, and the Now view. It lists what the session recalled (results of memory_search, kb_search and memory_get, main conversation and subagents), what it stored (memory_store and memory_extract), and every pinned memory of every project, named by project, at most 20 with a count of the rest. Memories carry Pin or Unpin, matched by id against the pinned list, and Forget. Knowledge results have neither. The recalled and stored lists start empty after a reload of the panel, /clear and /resume, and say so. Leaves searching, reviews and charts to the other parts.
Depends on: none
Done when: a memory recalled in a desktop session appears in Now, and pinning, unpinning and forgetting it there takes effect in the store.

### Part 2: Search memories, knowledge and past sessions
Scope: the Search view: one text field and a choice of memories, knowledge or past sessions; results with their text opened in place; Pin and Forget on memories. Includes the engine change that makes a panel search read-only. Checks first that a text field works in the desktop pane. Past sessions say so when the transcript archive is off.
Depends on: Part 1
Done when: a search typed in the pane finds a stored memory, and afterwards the eval report and that memory's access count are as before.

### Part 3: Answer sync reviews
Scope: the Reviews view for new pins from other machines, edits of pinned memories, conflicts (keep the current text or use another; merging by typing is left to the CLI) and held deletions, each answered by buttons through the engine's command line, with the count on the view button. Includes the engine change that gives the review list in a machine-readable form with each item's full text. Refusals of the review commands are shown as they are answered.
Depends on: Part 1
Done when: every kind of waiting item except a typed merge can be read and answered in the pane, and the sync review list no longer holds it.

### Part 4: Stats
Scope: the Stats view: token use today (since local midnight), over 7 and over 30 days, as `panel status` counts them; how often recalled memories were used, as the eval report gives it over 7 days; memory counts by tier as `panel status` counts them, left out where it reads none; and near-duplicate groups, looked for only on a press because it loads the embedding model. A duplicate can be forgotten after it has been opened in full.
Depends on: Part 1
Done when: the figures match `panel status` and the eval report for those windows, and a figure nothing counted is left out rather than shown as zero.

## Risks to settle in Part 1

- That the mod can call the plugin's own MCP server from a desktop session (expected name `plugin:total-recall:total-recall`) is read from the Claude Code mod types, not yet observed. Part 1 checks it first; if it fails, the parts stop and this design is reopened.
- The pane has one scroll and little width. If a view does not fit, the part caps its list and says how many are not shown.
