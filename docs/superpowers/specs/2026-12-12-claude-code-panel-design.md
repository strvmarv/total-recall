# A panel in Claude Code that shows total-recall at work

Detail for the parts is in `2026-12-12-claude-code-panel-notes.md`, and what each state of the panel contains is in `../mockups/2026-12-12-claude-code-panel.md`.

## Goal

total-recall does its work out of sight. A person using it in Claude Code gets a panel, as a docked sidebar or a one-line bar, that shows what it did this session, what it holds, what it costs in tokens, and what needs their attention.

Success: the person learns of a problem (a failed backend, sync items waiting, an available update) from the panel without asking, and can read pin cost and token usage at a glance, with numbers that are right.

## Non-goals

- The transcript archive: no section and no status for it.
- Showing pin text, unpinning, insights, retrieval hit rate, or a button that opens the web UI.
- A panel in any host other than Claude Code.
- A count of how often pins are injected.
- Live token usage: the numbers are as of the engine's last usage import.

## Shared decisions

- **Reference.** A part follows the design notes and the mockup. Where it has to differ, its own spec says so under a deviation heading.
- **Switched off until complete.** Only the last part makes Claude Code load the mod (the `modules` entry of `hooks/hooks.json`). Earlier parts merge to `main` without it, and test and check the mod from a temporary copy that adds it. No part bumps the version or releases.
- **One read-only source.** The panel's engine values come from one command, `total-recall panel status --json`. Each part adds the values it draws. The command never writes to the database, migrates it, creates a file or uses the network.
- **Unknown is not zero.** A value that cannot be read is absent, and what depends on it is left out.
- **Never in the way.** No hook waits on the engine before letting a prompt or tool call through. Every hook catches its own errors, and blocks and rewrites nothing.
- **Nothing reaches the model** except the fixed prompt of a button the person pressed. No such prompt carries text that came from memory, a sync repository or a release.
- **Own engine only.** The mod runs the already provisioned engine of its own plugin. It never provisions one and never runs a `total-recall` found on PATH.
- **Other hosts unchanged.** No manifest, hook or behaviour of another host changes.
- **Toolchain.** The mod's logic is plain JavaScript tested by zero-dependency Node tests on Node 20. Engine code stays NativeAOT-safe.
- **Documentation.** Each part keeps the contributor notes current. User documentation for the panel arrives with the last part; a fix users see on its own is documented with its part.

## Breakdown

### Part 1: A one-line bar and command show total-recall in Claude Code
Scope: the read-only status command with storage and pin values, the line bar with session search and stored counts, `/total-recall-panel` and the saved sidebar, line or off choice, and the harness that loads the switched-off mod for tests and live checks. The sidebar, tasks, token usage, attention and git sync belong to other parts.
Depends on: none
Done when: with the mod loaded from the temporary copy, the bar shows the pin count and token cost and counts searches and stores, and the command changes and reports the choice.

### Part 2: A docked sidebar shows the session, memory, knowledge and tasks
Scope: the sidebar and its docking rules, the sections for this session, memory, pins, knowledge and tasks, the tasks chip on the bar, the Compact and Clear buttons and the first-time card.
Depends on: Part 1
Done when: in a wide fullscreen terminal the sidebar docks with those sections, and in a narrow or non-fullscreen one the bar shows instead.

### Part 3: Claude Code token usage is counted correctly
Scope: the usage import counts each assistant message once and includes subagent transcripts, the daily rollup no longer replaces a day's total with part of it, and a one-time repair corrects stored rows that a transcript proves wrong. Daily totals already rolled up are not corrected. No panel work.
Depends on: none
Done when: for usage recorded from now on, and stored usage not yet rolled up whose transcript is still on disk, `total-recall usage` reports each message once with subagent usage included, no rolled-up day changes when the repair or a later rollup runs, nothing already counted is sent to Cortex again, and running the repair again changes nothing.

### Part 4: The sidebar shows token usage for today, 7 days and 30 days
Scope: the token values in the status command and the TOKENS USED section.
Depends on: Part 2, Part 3
Done when: the section shows input (cache included) and output totals for today since local midnight and for the last 7 and 30 days, matching the usage tables.

### Part 5: The panel shows what needs attention
Scope: the NEEDS ATTENTION section and the bar's attention count, for storage fallback, embeddings out of date, retrieval regression, self-test failure and an available update with its Update button. Sync rows belong to Part 6.
Depends on: Part 2
Done when: each condition produces its row and raises the bar's count, and with none of them the section is absent.

### Part 6: The panel shows git sync state and can sync
Scope: the SYNC section, Sync now, and the attention rows for review items, held-back memories and failing sync, with the Review button.
Depends on: Part 5
Done when: with git sync set up the section shows its last success and Sync now runs one sync; without it nothing about sync appears.

### Part 7: The panel is switched on for Claude Code users
Scope: the `modules` entry, user documentation, a check that a Claude Code build without mod support still loads the plugin, and a full live check. It merges when the person is ready to release, and the release follows at once, because the marketplace installs from `main`.
Depends on: Part 4, Part 6
Done when: a session of the plugin in Claude Code shows the panel, and a build without mod support loads the plugin's hooks and MCP server with no error.
