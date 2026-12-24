# The panel's Now view: see and fix what this session used

Parent: #276, Part 1 (docs/superpowers/specs/2026-12-23-desktop-panel-views-design.md)

## Goal

In the desktop sidebar a person can see which memories the session recalled and stored, and which are pinned, read any of them in full, and pin, unpin or forget them there.

## What the person sees (desktop surface only)

Two view buttons, `Overview` and `Now`, under today's top buttons. `Overview` is today's sidebar, unchanged, and is shown first. The chosen view is kept for the session. After a reload of the mod, `/clear` and `/resume` the view is `Overview` again and the recalled and stored lists, the open row and any pending confirm are empty. `$.state` outlives a reload, so `session.start`, raised on load and reload, resets them.

`Now` has three lists, in this order:

1. **Recalled this session**, newest first, at most 20.
2. **Stored this session**, newest first, at most 20.
3. **Pinned**, every pin of every project, each named by project (`global` for none), at most 20 with a count of the rest.

A row is one line of the text, cut to the pane. Pressing it opens it: the whole text, plain, with its buttons below. One row is open at a time. An empty recalled or stored list says nothing was recalled or stored yet; a list past its cap says how many are not shown (`200 or more` when the pinned read stops at 200).

Buttons on an open row:

- `Pin`, or `Unpin` when its id is in the pinned list; neither is shown until the pinned list has been read. A `memory_pin` error that says `hot entries are limited to` shows `too long to pin`; any other shows `could not pin`. Pin keeps the memory's project; a memory with none is pinned everywhere. Unpin leaves it in the hot tier, as unpinning does elsewhere.
- `Forget`. The first press changes it to `Confirm forget`, or `Confirm forget on every machine` when there is no status or storage name, the storage is `cortex`, git sync is joined (`sync.joined`), or the storage is `git` and `sync` is null; the second deletes. A delete that answers `deleted: false` says `no longer stored`. Closing the row, opening another or leaving the view drops the confirm.
- Knowledge entries, pinned ones included, have no buttons.

The terminal draws exactly what it draws today, also when a desktop is attached to the same session.

## Where the lists come from

- **Recalled and stored** are recorded by the panel's existing `tool.call` hook, for the main conversation and subagents, from successful calls only: `memory_search` and `kb_search` results, a `memory_get` that found an entry (recalled); `memory_store` (id from the result, text from the call) and `memory_extract` results (stored). An id already listed moves to the top. A result that cannot be read adds nothing: one large enough for Claude Code to set aside in a file is such a case, a known limit that `docs/panel.md` states. A successful `memory_delete` by anyone removes that id.
- Each row keeps the id, whether it is memory or knowledge, its project when known and a one-line preview; the lists live in `$.state`.
- **Opening a row** reads the entry with `memory_get` through the panel's own call, so the text shown is what is stored now. An entry that is gone says `no longer stored` and leaves the lists. Buttons appear only once the full text is shown. So that a long memory is not set aside in a file, `memory_get` carries `_meta["anthropic/maxResultSizeChars"] = 500000` as `session_start` does (an engine change, with `catalog.json`). An answer that still cannot be read says `could not show this memory`, keeps the row and offers no buttons. Control characters other than newline and tab are removed before any text is drawn.
- **Pinned** is `memory_list` with `sticky: true`, read in pages of 20 (`limit`, `offset`) up to 200, so no answer is large enough to be set aside. A page that cannot be read says the pinned list could not be read, never that nothing is pinned. It is read while `Now` is shown in a placed pane: when the view is opened, after a panel write, and at the end of a turn in which a tool that moves or changes memories ran, `memory_update` and a pinned `memory_store` included. Never from drawing.

## Calls

- The panel calls the server the session's own total-recall tools come from: `plugin:total-recall:total-recall` (observed working from a desktop session on 2026-12-23), or `total-recall` for a hand-configured server, told apart by the tool-name prefix the hook has seen; before it has seen one, the plugin's name is tried first.
- Panel calls do not raise `tool.call`, so they appear in no list and add to no Overview count. After a successful write the panel reads the pinned list and the status again.
- One write at a time: while one is out its buttons do nothing. A failed or refused call leaves the row, says `could not pin`, `could not unpin` or `could not forget` under it, and logs the call name without any memory text.
- Where the server lacks a tool, or cannot be reached, the view says the list or action is not available there.
- Where the tools answer from another store than the configured one, nothing dead is shown. Under a `(... failed)` storage name the view says the pinned list and actions are not available and draws no buttons. In `cortex` mode `kb_search` answers with remote ids the local store cannot read, so those rows cannot be opened and say so.
- No call adds to what the model is given, and no button submits a prompt.

## Rules

- Memory text is drawn as plain text and never written to the debug log.
- Elements or props newer than the oldest mod build the panel supports are guarded or not used.
- `docs/panel.md` describes the view, and the panel row of AGENTS.md changes with it.

## Testing

Pure logic (reading each tool's result, list order and caps, the confirm steps) by the logic tests; drawing and calls by `claude plugin test`, including that the terminal tree is unchanged; then a live check in the desktop app before the pull request: a recalled memory appears, opens, pins, unpins and is forgotten.

## Deviations from the parent design

- The delete warning also covers `cortex` mode and unknown sync state, where the parent names git sync only.
- `memory_get` gains the result-size mark, a small engine change the parent's Part 1 does not mention.
