# Paseo panel Part 4: memory actions

Extends `2026-12-30-paseo-panel-redesign-design.md` (section Memory). It settles what that section left open: how the
panel writes without a running server.

## Intent

The person curates memory from the panel: search it, add to it, correct it, pin and unpin, forget, and clear
near-duplicates.

## Approaches

- **One-shot engine command (chosen).** Each action runs the engine once. Nothing stays running and nothing works in
  the background. Each search and edit loads the embedding model again.
- **A `total-recall serve` started on the first action.** No engine work, and no reload of the model, but it keeps about
  220 MB, does the server's background work, and may upgrade a database an older agent still uses.
- **The web UI's HTTP server.** As the server above, with a port and a token added.

## The engine command

`total-recall panel act`, one request as JSON on standard input, `{"tool": "...", "arguments": {...}}`, one JSON answer
on standard output. Standard input, so that memory text is in no process list.

- Tools, and no others: `memory_store`, `memory_update`, `memory_delete`, `memory_pin`, `memory_unpin`,
  `panel_search`, `insights`. Each is run by **the handler the server uses**, so limits, scoping and answers are the
  agents' own.
- It never creates or upgrades a database. It refuses when there is none, when its schema version is not the engine's
  own (older or newer), and when the stored embeddings are of another embedder.
- It imports nothing, sweeps nothing, syncs nothing, checks for no update and writes no file but the database.
- Storage: `sqlite`, `git` (the next sync carries the change, as for any local change) and `cortex` (the change is
  queued and goes out when a server next syncs). Not `postgres`, and not a fallback store. A refusal is named.
- Exit 0 with a state for every outcome it could name; 2 for an engine without the command, as elsewhere.

## The panel

The `Memory` tab, top to bottom: a search box, an `Add` button, `Find duplicates`, then either the search's results or
`RECALLED BY THIS AGENT`, `STORED BY THIS AGENT` and `PINNED`.

- **Search** runs on enter. Results are memory and knowledge cards; knowledge can be read, not changed.
- **Add** opens a modal: the text, `This project` or `Everywhere` (this project by default), and `Pin`, offered within
  the pin length limit.
- An open memory card has **Edit** (a modal with the text), **Pin** or **Unpin**, and **Forget**.
- **Find duplicates** lists groups of near-duplicates; each member opens and can be forgotten.
- The Claude Code panel's rules hold: an action only on a card whose whole text is shown, one change at a time, a second
  press to forget, no changes on a fallback store.
- After a change the lists on show are read again. A failed change says why and keeps the text the person typed.
- When the engine refuses, the tab still shows what it shows today and says why the actions are off. An engine without
  `panel act` reads as too old.

The daemon runs one action at a time, with a time limit of 60 s. All of it is for the host's owner only. No memory text
is logged.

## Non-goals

Tags, type and project of an existing memory; promoting and demoting; changing the knowledge base; `postgres`.

## Checked first

How long `panel_search` and `memory_store` take as one-shot runs of a published engine, on this machine. If it is more
than a few seconds, the approach is reopened before anything is built on it.

Measured 2026-12-30 with the released 4.32.0 engine on Linux, on a throwaway store of a few entries: a server started,
asked once and ended took 0.4 s for `memory_store` and for `memory_search`, model load included.

## Testing

Engine: .NET tests for each tool through the command, for each refusal, and that a refused or missing database is left
byte for byte as it was. Plugin: logic in plain `.js` with Node tests, the typecheck, and checks by hand in Paseo.
