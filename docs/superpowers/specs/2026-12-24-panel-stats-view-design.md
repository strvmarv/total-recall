# The panel's Stats view

Parent: #276, Part 4 (docs/superpowers/specs/2026-12-23-desktop-panel-views-design.md)

## Goal

In the desktop sidebar a person can see how many tokens were used, how often recalled memories were used, how many memories each tier holds, and which memories look like near-duplicates, and can read and forget a duplicate there. Why: today those figures and the duplicate list need a terminal or the web UI.

## Non-goals and anti-goals

- No charts, no history beyond the windows below, no health score, pin candidates or retrieval gaps.
- No merging, editing, pinning or unpinning of duplicates, and no "keep the newest" button.
- The terminal sidebar, the `Overview` view and the `Now` view look and behave as before, apart from the added `Stats` view button.
- A failure here would be: a figure shown as zero when nothing counted it; a duplicate scan that looks complete when it was not; a delete without the two presses of `Now`; anything added to what the model is given.

## Approaches

1. **A third view that reuses `Now`'s row opening and two-press `Forget`** (chosen): one delete path to keep safe.
2. A separate module with its own rows and delete: less change to `Now`, but a second copy of the confirm and write rules.
3. Duplicates as a fourth list in `Now`: ruled out by the parent design, which puts them in Stats.

For the scan's size, chosen at definition: keep the tool's limit of 200 memories and say how many were checked. Checking every memory makes a press slower as the store grows; saying nothing hides that memories were missed.

## What the person sees (desktop surface only)

A third view button, `Stats`, after `Now`. The view has four sections, in this order.

1. **Tokens used.** Today, 7 days and 30 days, in and out, from the panel status the sidebar already holds, labelled as on `Overview`. A figure nothing counted is left out, with no dash (`today    12k in`); a window with no counted figure has no row; with no row, or no token figures at all, there is no section.
2. **Recall, last 7 days.** The share of scored searches whose results were used, and the number of scored searches, for example `used in 40% of 30 searches`. These are the eval report's `hitRate` and scored count for `days: 7`, its default source and grace time. With no scored search it says `no scored searches in the last 7 days` and shows no percentage. It says `could not read the recall figures` when the call fails or the answer has no scored count.
3. **Memory.** `hot`, `warm` and `cold` as on `Overview` (`hot` without pinned). No section when panel status reads none.
4. **Near-duplicates.** A `Look for duplicates` button. While the scan runs it says so and a second press does nothing. The result says how many memories were checked, and of how many when the limit stopped it, for example `checked 200 of 512 hot and warm memories`. With no group it says none were found among those checked. It says that duplicates are looked for within each tier: a hot copy and a warm copy of one text are not grouped (the scan's existing rule, unchanged). A failed or unreadable scan says `could not look for duplicates`. A result says how long ago it was made, because deletes made elsewhere (sync, the CLI, another session) do not reach it; opening a row always reads what is stored now.

Each group lists its members, one line each, marked `pinned` when the id is in the pinned list; while that list is not read or could not be read, the section says pins are not marked. At most 10 groups and 5 members of a group are drawn, each with a count of the rest. Pressing a row opens it as in `Now` (one row open in the pane at a time): the whole text, plain, then `Forget` with the same confirm, the same wording, the same refusal of quick second clicks and the same one-write-at-a-time rule. A duplicate has no `Pin` or `Unpin`. The open row names the memory's project as in `Now`: the scan spans all projects. An entry that is gone says `no longer stored` and leaves the lists. A forgotten memory leaves its group and `Now`'s lists; a group with fewer than two members is not drawn.

The last scan result is kept until the view's state is reset (reload of the mod, `/clear`, `/resume`), when the view is `Overview` again. A reset gives up a scan still out and drops its answer. The button can be pressed again to scan anew.

## Where it is not available

- In `postgres` mode, and under a `(... failed)` storage name, sections 2 and 4 say they are not available here and draw no button: both reports read the local database. Sections 1 and 3 follow panel status as `Overview` does.
- While panel status says stored memories wait to be re-embedded (`reembed` true, which includes `on_model_change = warn`), section 4 says duplicates are not available until then and draws no button and no earlier result: the scan would compare unlike vectors. An unknown value (`null`) draws the button.
- A server that lacks a tool, or cannot be reached, gets the same "not available here" in that section only; the rest of the view works.

## When reads run

- Panel status is read when the view is opened, and otherwise on the panel's usual schedule.
- The eval report is read when the view is opened, at the end of a main-loop turn and from the panel's minute timer, only while `Stats` is shown in a placed pane. Never from drawing.
- The pinned list is read by the rules of `Now`, with `Stats` also counting as a view that shows it once a scan has a result.
- The duplicate scan runs on a press alone, because it loads the embedding model. The server answers one call at a time, so other calls, the assistant's memory search and store included, wait until the scan ends. This was accepted at definition; `docs/panel.md` says it, and that with a remote embedding provider (`openai`, `bedrock`) a press sends those memory texts to that service and may take longer.
- Panel calls raise no `tool.call`, record no retrieval event and change no access count.

## Engine changes

- `eval_report` answers a `scoredEvents` count beside `totalEvents`: a search still waiting for feedback is in the second and not the first, and a rate over none must not read as 0%.
- `insights` answers how many memories the near-duplicate scan checked and how many hot and warm memories there are.
- `insights` carries `_meta["anthropic/maxResultSizeChars"] = 500000`, as `memory_get` does, with `catalog.json`.
- Both changes only add fields; the CLI and web UI are unaffected. Tests cover each.

## Rules

- Memory text and previews are plain text, with control characters other than newline and tab removed, and are never written to the debug log.
- Elements or props newer than the oldest mod build the panel supports are guarded or not used.
- `docs/panel.md` describes the view, and the panel row of AGENTS.md changes with it.

## Testing

Logic tests for reading the two answers, the left-out figures, the caps and counts, and forgetting from a group; `claude plugin test` for drawing, when calls run and do not run, and that the terminal tree is unchanged; engine tests for the new fields. Then a live check in the desktop app before the pull request: the figures match `total-recall panel status` and the eval report, and a stored pair of duplicates in one tier is found, opened and forgotten, and the time of a scan of 200 memories is noted in the pull request.

## Left to the builder

Module layout, where the scan result is kept, the exact wording not quoted above, and the field names of the scan counts.

## Deviations from the parent design

- `eval_report` and `insights` gain fields and `insights` the result-size mark, which the parent's Part 4 does not name (its Shared decisions allow an engine addition).
- The scan stops at 200 memories, and the view says so.
- Near-duplicates are also unavailable while memories wait to be re-embedded, a case the parent does not name.
