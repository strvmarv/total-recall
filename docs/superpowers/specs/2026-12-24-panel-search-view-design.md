# The panel's Search view: memories, knowledge and past sessions

Parent: #276, Part 2 (docs/superpowers/specs/2026-12-23-desktop-panel-views-design.md)

## Goal

In the desktop sidebar a person can search stored memories, knowledge and past sessions, read a result in full, and pin or forget a memory there. Searching changes neither the retrieval metrics nor how memories are ranked, promoted or aged.

## What the person sees (desktop surface only)

A fourth view button, `Search`, between `Now` and `Stats` (today: `Overview`, `Now`, `Stats`). It holds, top to bottom:

1. A choice, `Memories` (the first), `Knowledge`, `Past sessions`.
2. A text field. Enter searches. Nothing is searched while typing.
3. The results, at most 10, best first, or one line saying why there are none: `searching…`, `nothing found`, `search failed`, `not available here`, or, for past sessions, the engine's own message when the archive is off or not set up.

Changing the choice with text already searched searches again. An empty or blank field searches nothing. A newer search replaces one still out, and the older answer is dropped.

A result row is one line of its text, cut to the pane, with a dim line under it: the project (`global` for none) for a memory, the source for knowledge, and the project and date for a past session. Pressing it opens it in place, one row at a time, plain text:

- **A memory:** read whole with `memory_get`, as in the Now view, with `Pin` or `Unpin` and `Forget`, under Now's rules (confirm, one write at a time, no buttons until the whole text is shown).
- **Knowledge:** read whole with `memory_get`; no buttons. A result from the remote Cortex knowledge base shows the text the search returned, and says `cut` when that text was shortened.
- **A past session:** the matching passage the search returned (the returned `text` already has no chunk header, so the row line is its first line), with its date and project; no buttons.

The rows of the results are kept with the panel's state; the full texts of remote knowledge results are kept in the mod's memory, as the open row is, because a state value is limited in size. The query, the choice and the results are dropped on a reload of the mod, `/clear` and `/resume`, and kept while the person moves between views.

The terminal draws exactly what it draws today.

## Engine: a read-only search tool

A new MCP tool, `panel_search`: arguments `query` (required, not blank) and `kind` (`memory` or `knowledge`, required).

- It runs the same hybrid search as `memory_search` over all tiers of that content type, with the same default scope, and returns at most 10 results.
- It **only reads**: no access count or last-access time is changed, no retrieval event is recorded, nothing is queued for sync.
- Each result carries id, content type, tier, project, source, score and a preview (the start of the content, at most 500 characters).
- In `cortex` mode `kind: knowledge` asks the remote knowledge base, as `kb_search` does; those results are marked remote and carry their content, cut to 20,000 characters each (marked as cut when it was), so ten results stay a moderate answer. When the remote cannot be reached the tool answers with `isError: true`, so the view says `search failed`, never `nothing found`. What the Cortex server itself records about such a query is outside this change.
- It carries `_meta["anthropic/maxResultSizeChars"] = 500000`, as the other tools whose whole answers the panel reads.
- It is listed with `_meta.ui.visibility: ["app"]`, so Claude Code keeps it from the model; the panel calls it with `asApp`. Another host may still show it to its model; that is harmless, as it only reads, and its description says it serves the panel.
- It is registered in every storage mode, is in `catalog.json`, and is not on the web UI's allowlist.

`memory_search` and `kb_search` behave as before.

Past sessions use `transcript_search` unchanged, with `scope: "all"` and `top_k: 10`. It records no retrieval and touches no memory; its usual catch-up of the current session into the archive still happens. Automated sessions are left out, as by default.

## Availability

- The `Search` button is drawn only on builds where the panel draws its usage bars (2.1.355 and later), the builds on which the desktop `Input` and `Select` have been observed or are expected to work. Older builds keep the three buttons they have.
- Under a `(... failed)` storage name the view says search is not available and draws no field.
- `postgres` has no transcript archive: `Past sessions` is not offered there.
- An engine without `panel_search` (a hand-configured older server) makes the view say `not available here`. The panel never falls back to `memory_search` or `kb_search`.

## Rules

- Searches and results add nothing to what the model is given, submit no prompt and add to no Overview count.
- Queries and result text are never written to the debug log, and are drawn as plain text with control characters other than newline and tab removed.
- Searches run only from a press or Enter, never from drawing.
- `docs/panel.md` describes the view. `docs/tools.md` and `AGENTS.md` list the new tool, and their tool and handler counts change with it, as do the tests that assert those counts and which tools carry `_meta`.

## Testing

- Engine: `panel_search` returns what a search finds and leaves access counts, last-access times, the retrieval log and the sync queue as they were; the cortex knowledge path, unreachable included; the tool listing's `_meta`; the catalog drift guard.
- Panel: pure logic (answers to rows, stale answers, availability) by the logic tests, past-session hits shaped as the engine returns them included; drawing and calls by `claude plugin test`, including that the terminal tree is unchanged.
- Live in the desktop app before the pull request: first that `panel_search` is callable from the panel and absent from the model's tools. If the model still sees it, it ships that way (it only reads) and the pull request says so. If the panel cannot call it while it is hidden, the `_meta` mark is dropped, the tool is listed normally and the pull request says so. Then a search finds a stored memory, and afterwards `eval_report` and that memory's access count are as before.

## Approaches

1. **A flag on `memory_search` and `kb_search`.** Smallest, but an older server ignores the flag and records the search, and the model could pass it.
2. **A panel-only tool (chosen).** More code, but an older server fails visibly, previews keep answers small, and the model's tools are unchanged.
3. **A command-line call per search.** Loads the embedding model each time; seconds per search.

## Already checked

A throwaway mod on 2026-12-24 showed that a `Select` and an `Input` work in the desktop pane.

## Deviations from the parent design

- In `cortex` mode a knowledge search reaches the Cortex server, which may record it; only local records and counts are guaranteed unchanged.
- The `Search` button is not drawn on builds older than 2.1.355.
