# The panel's docked sidebar

Parent: #193, Part 2 (docs/superpowers/specs/2026-12-12-claude-code-panel-design.md)

The second slice of the Claude Code panel: a sidebar beside the transcript that shows the session, what
total-recall holds and the session's tasks. Part 1 (`2026-12-12-panel-line-bar-design.md`) gave the line
bar, the command, the saved choice and `total-recall panel status`. The mockup is
`../mockups/2026-12-12-claude-code-panel.md` (A, B, D, E, F); the behaviour notes are
`2026-12-12-claude-code-panel-notes.md`.

## Intent

A person sees what total-recall is doing and holding without asking, in a panel that stays beside the
conversation when the terminal has room and falls back to the one-line bar when it does not.

## Goals

- A docked sidebar with a status line and the sections THIS SESSION, MEMORY, PINS, KNOWLEDGE and TASKS.
- A tasks count on the line bar.
- `Compact` and `Clear` buttons, a `Bar` / `Hide` header and a first-time card.
- Memory and knowledge counts in `total-recall panel status`.

## Non-goals

- NEEDS ATTENTION and the bar's attention count (Part 5), TOKENS USED (Part 4), SYNC and `Sync now`
  (Part 6), switching the panel on for users and its user documentation (Part 7).
- Tasks from before the panel saw them: after `/resume` the list starts empty.
- Pin text, hosts other than Claude Code, the transcript archive.

## Anti-goals

- A sidebar that takes over the screen: it is never opened where it would be drawn above the prompt.
- A number shown as 0 because it could not be read.
- A panel that adds anything to the model's context, other than the fixed prompt of a button the person
  pressed.

## Constraints

Those of the parent's Shared decisions and of Part 1. The mod stays switched off: `hooks/hooks.json` and
`.claude-plugin/plugin.json` are unchanged.

## Approaches

The data source is the parent's (the read-only command). What was open here is where the sidebar's rules
live.

1. **A pure model in plain JavaScript (chosen).** `logic.js` decides which view shows and builds the
   sidebar as a list of sections and rows; `register.tsx` only draws it and talks to the mod API. Node
   tests in CI cover the rules.
2. **Draw directly in `register.tsx`.** Less code, but CI has no Claude Code, so the rules would only be
   checked by tests run by hand.

## Engine: two more values

`panel status --json` adds two keys, each `null` when unreadable, under Part 1's read-only rules:

| Key | Content |
|---|---|
| `memory` | `{hot, warm, cold}`: counts of memory entries of all projects; `hot` leaves out pinned entries |
| `knowledge` | `{collections, chunks}`: a collection is a knowledge row `status` counts as one; `chunks` is the other cold knowledge rows; no chunk row is loaded |

- One failing value never drops another.
- `postgres`: both `null`, as for `pins`. `cortex`: `memory` is read; `knowledge` is `null`.
- Without `--json`, the plain summary has a line for each.

## Which view shows

The choice is Part 1's (`sidebar` by default, `line`, `off`). With nobody at the prompt, nothing shows.

| Choice | Layout | Shows |
|---|---|---|
| `off` | any | nothing |
| `line` | any | the bar |
| `sidebar` | not fullscreen, or under 110 columns | the bar |
| `sidebar` | fullscreen, 110 columns or more | the sidebar once it is placed, else the bar |

- The mod learns the layout and width from a drawing (or a command's `presentation`), and opens the pane
  only when fullscreen and at least 110 columns wide. Until it has seen them it does not open it.
- An open the person did not ask for is placed from 144 columns (110 once they have asked for it); that is
  the engine's rule, and the bar shows while the pane waits.
- The column thresholds apply to opening only, on widths seen while no pane is docked: what a drawing
  reports with the dock beside it may be the transcript's width. A docked pane can no longer dock when the
  engine seats it `inline`; the mod then closes it, the choice unchanged, and the bar shows. Widening opens
  it again by the same rules.
- A sidebar behind another plugin's pane tab counts as there: the bar stays away.
- Closing the pane with its own close control saves the choice `line`. A close by the mod changes no
  choice.
- `off` and `line` close the pane.
- `Sidebar` (command or button) saves `sidebar` and opens the pane as the person's own act. Where it
  cannot dock, the bar stays and the person is told: the sidebar needs the fullscreen layout and at least
  110 columns.
- A pane that fails to open leaves the bar.

The bar's `Sidebar` button shows while the choice is `line`, and also while the choice is `sidebar` and the
pane is waiting although asking would dock it (fullscreen, 110 columns or more).

## The sidebar

A pane titled `total-recall`, asking for 34 columns. The buttons `Bar` and `Hide` and the status line stay
put; the sections scroll beneath them. A section with nothing readable is left out.

| Part | Content |
|---|---|
| Status line | `● ready · <storage>` and `checked <ago>`; or `engine not installed yet`, or `status unavailable`; `checking` before the first answer |
| THIS SESSION | `searches`, `used`, `stored` |
| MEMORY | `<n> hot · <n> warm · <n> cold`, and `Compact` when hot is over 0 |
| PINS | the count, and `~<n> tokens each injection` |
| KNOWLEDGE | `<n> collections · <n> chunks` |
| TASKS | `<done> of <total>`, one line per task, and `Clear`; present only while there is a task |

- `<storage>` is the storage text of the session's `session_start` result once the mod has seen one, so a
  fallback is not shown as the configured mode; before that, the engine's `storage`.
- `checked <ago>` stays right while nothing else happens (redrawn about once a minute while docked).
- `used` counts successful `memory_feedback` calls unless their `used` argument is false.
- Without a status, THIS SESSION and TASKS still show.
- A task's line is cut at the pane's width; finished, in-progress and pending tasks are told apart by
  their mark.

**Tasks** are folded from successful `TaskCreate`, `TaskUpdate` and `TodoWrite` calls of the main loop.
Of a subagent's calls only `TaskUpdate` is applied, to a task the panel already lists, because subagents
write the same task list; whether the ids are shared is checked live. `TaskCreate` adds its task,
`TaskUpdate` changes or (status `deleted`) removes the task it names, one the panel never saw is ignored,
and `TodoWrite` replaces the list. `Clear` empties
the panel's view only. `/clear` and `/resume` empty it; a reload of the mod keeps it.

**Compact** submits one fixed prompt asking for hot-tier compaction. The prompt carries no text from
memory.

**First-time card** (mockup D). The first time the sidebar docks, once ever, the card is the pane's whole
content, header and status line included, until `Got it`, `Bar` or the end of the session. It says `on this machine` only when the storage
is `sqlite`.

## The line bar

As Part 1, with `tasks <done>/<total>` after `stored` while there are tasks, and the `Sidebar` button above.

## Failures

As Part 1: every hook catches its own errors, logs the error's name only, and blocks and rewrites
nothing. A value or result the mod cannot parse is left out.

## Deviations from the parent design

- The `Sidebar` button also shows while the sidebar is waiting for width, not only while the choice is
  `line`. Without it a person on 110 to 143 columns would have to know the command.
- No KNOWLEDGE section in `cortex` mode. Knowledge searches are answered by Cortex, so local counts would
  mislead.
- The first-time card says `on this machine` only for `sqlite`; it is not true of synced or server
  storage.
- A subagent's `TaskUpdate` of a listed task is applied, where the notes ignore every subagent call.
  Ignoring it would leave a task the subagent finished shown as unfinished.

## Testing

- C#: the two new values over seeded, empty and missing databases and each storage mode; the database stays
  byte-identical.
- Node (`test:shim`): parsing the new values, the view rule over choice, layout and width, task folding,
  the counters and the sidebar's model for each state.
- `claude plugin validate` and `claude plugin test`: the drawn pane and bar, the buttons, opening and
  closing, the first-time card, and that nothing runs with nobody at the prompt.
- A live check in a real terminal, from the temporary copy with a locally published engine. First it
  records what width a drawing reports with the pane docked and what happens to a docked pane when the
  terminal narrows, and whether a subagent's task ids are the main loop's. If they are not, every subagent
  call is ignored and that deviation is dropped. Then: fullscreen at
  144 columns or more, between 110 and 143, under 110, the normal layout, the close control, the card,
  each button, tasks, `/clear` and `/resume`. What cannot be driven is listed in the PR.

## Left to the builder

The module split inside `hooks/panel/`, the wording of the fixed prompt, notices and plain summary, the
task marks, number formatting and timeouts.
