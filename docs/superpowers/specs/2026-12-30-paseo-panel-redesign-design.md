# The Paseo panel as a desktop panel

Extends `2026-12-28-paseo-plugin-design.md`. Part 1 of that design (read-only `Overview` and `Memory`) is built on this
branch. This design replaces its "Later parts" section, and its non-goals about tasks, context use, pull requests and
the issue and pull request lists. Everything else there still holds, unless this document says otherwise.

## Intent

The Paseo panel lacks much of what the Claude Code panel offers, and Paseo's own views of tasks, context and pull
requests show too little, leave some things out, or are not visible at a glance. The panel is not bound to Claude
Code's layout or functions: it should look like a desktop application and use what Paseo offers.

The person opens it to do three things: watch the focused agent, start work, and curate memory.

## Goals

- The focused agent's context, tasks and memory use are readable at a glance.
- Picking an issue or pull request opens Paseo's New workspace screen with the prompt filled. The person checks host,
  isolation and base, and presses enter themselves.
- Memory can be searched, added to, edited, pinned, forgotten and cleared of near-duplicates.

## Non-goals

- The `Stats` view (near-duplicates move to `Memory`).
- The 5-hour and 7-day limits, which Paseo already shows well. Context use in the composer pill, for the same reason.
- A board of all agents.
- Git sync join, start and leave, and transcript archive upkeep, unless asked for later.

## Anti-goals

Those of the first design, and:

- Sending a prompt, or starting an agent, without the person pressing enter.
- Text written by other people (issue or pull request titles) reaching a prompt unless the person's template asks for it.

## Look

Cards on the panel surface, rounded, with soft borders and a hover state; Paseo's theme colours and proportional font;
Lucide icons; status chips; thin progress bars; a segmented control for the tabs; a modal for editing. Three layouts
were mocked in Paseo; the person chose this one over a single page with one search box and dense rows, and over a
full-page board.

## Tabs

### Agent

In this order: the status chips (ready, storage, sync age, items to review); warnings, when there are any; a context
card (percentage in large type, used of maximum, bar); a tasks card (done of total, bar, every task with its state);
a memory card (searches, used and stored by this agent); store counts and tokens used; the data folder and engine
version.

- Context comes from the agent's `lastUsage.contextWindowUsedTokens` and `contextWindowMaxTokens`. Without both, there
  is no context card.
- Tasks come from the `todo` items of the agent's timeline, the latest one winning. An agent with none gets the list
  folded from its task tool calls, total-recall's and Claude Code's, with the Claude Code panel's `tasksAfter` (the
  builder check's suggestion, taken). Whether Claude agents in Paseo produce `todo` items is **not yet checked** and is
  the first thing to check. Without tasks from either there is no tasks card.

### Work

A filter box, a `Mine` toggle, then `PULL REQUESTS` and `ISSUES` as cards: every open one of the workspace's
github.com repository, up to 50 of each, most recently updated first. A card shows the title, number, age, assignee or
author, and its state in words (approved, checks failed, in review, draft, merge conflict, changes requested). `Mine`
shows those assigned to or written by the signed-in `gh` user, asked for as such, so that it cannot miss an older one
that is not among the 50. The filter box filters only what is listed. Pressing a card starts work on it; a small icon opens it
on GitHub. When more are open than are listed, the card list says so and links to GitHub.

- The daemon side reads through `gh`, reusing the rules in `shared/panel/logic.js` (repository from `origin`, query,
  status marks). Without a signed-in `gh` the tab says so.
- It reads only while the tab is on show, at most once every few minutes, and on a refresh button.
- Settings `issues` and `pullRequests` turn each list off. This is the plugin's first traffic to a third party, so
  `PRIVACY.md` and the plugin README say what is sent, when this part ships.

### Starting work

1. The plugin keeps the chosen item and switches Paseo's sidebar to its own hidden-purpose view
   (`client.sidebarView.select`), because only a sidebar view is given `navigation.openProject`.
2. The view calls `openProject` with the workspace's project and switches back.
3. A composer item on the New workspace screen writes the prompt. It writes about half a second after it appears,
   checks that the text stayed, and writes again a limited number of times if not. An immediate write was lost on the
   first open after an app start.

Proved by a throwaway plugin on desktop, Paseo 0.22.4, including the first open after a restart. Not tried on a phone.

- A prompt is written once per choice, and is dropped if the New workspace screen does not appear within a short time,
  so that it cannot land in a later, unrelated one. Text already in the box is kept, with ours after it.
- If opening fails, the panel says to press New workspace; the prompt still fills there.
- For a pull request whose branch is in the same repository, its branch is preset as the base (`setBaseRef`, from a
  New workspace item). For a fork it is left alone.
- Known limit: the switch back selects Paseo's default sidebar.

Two settings hold the templates, one for issues and one for pull requests, with `{number}`, `{url}` and `{title}`.
Defaults: `Work on issue #{number}: {url}` and `Review pull request #{number}: {url}`. A title is put in as one line
without control characters.

### Memory

A search box, an `Add` button, then what a search found, or `RECALLED BY THIS AGENT`, `STORED BY THIS AGENT` and
`PINNED` as cards. An open card has `Edit` (modal), `Pin` or `Unpin`, and `Forget`. `Find duplicates` lists groups of
near-duplicates to forget from.

The rules of the Claude Code panel hold: an action only on a card whose whole text is shown, one change at a time, a
second press to forget, no changes on a fallback store. `Add` can pin, within the pin length limit. Search uses
`panel_search`, which records nothing.

All of this needs a running server. **This part gets its own short design first**: when the plugin may start one, and
how it avoids migrating a database that an agent's older engine still uses.

### Sync (later)

A fourth tab: state, sync now, and answering what waits, as in the Claude Code panel. Designed in
`2026-12-31-paseo-panel-sync-tab-design.md`.

## Composer pill

Above an agent's composer: `tr · 3/6 tasks`, or `tr` when the agent has no tasks. Pressing it opens the panel in the
Explorer. Tried in the mockup.

## Approaches

For where things live:

- **Sections in one `Overview` tab**, as in Claude Code: familiar, but long. Picked first, then replaced.
- **A tab for each job (chosen):** `Agent` stays short, `Work` and `Memory` get room.

For the issue list:

- **A sidebar view as its home:** one supported call away from New workspace, but it replaces Paseo's project and
  workspace list. Rejected.
- **A panel tab, with the sidebar view as a momentary relay (chosen):** one press, at the price of using an API for a
  purpose it was not made for.
- **A panel tab, person presses New workspace:** no trick, one press more. Kept as the fallback.

## Parts

Each is its own pull request.

| Part | Content | Engine change |
|---|---|---|
| 2 | The new look, `Agent` tab, composer pill | none |
| 3 | `Work` tab, starting work, templates | none |
| 4 | `Memory` tab (own design first) | likely; needs a release |
| 5 | `Sync` tab (own design first) | to be seen |
| 6 | Publishing, as Part 5 of the first design | none |

The `Memory` view of Part 1 takes the new look in Part 2 and stays read-only until Part 4. Its `panel pins` and
`panel show` commands are not in any release yet, so with a released engine the pinned list and a memory's text are
unavailable until this branch is released.

## Testing

As in the first design: logic in plain `.js` with Node tests in `test:shim`, the typecheck job, and checks by hand in a
real Paseo app, recorded in the pull request. The starting-work flow is checked by hand on the first open after an app
start and on a later one.

## Left to the builder

Component structure, spacing, icons, contract names, the retry timings, and the order of work inside a part.
