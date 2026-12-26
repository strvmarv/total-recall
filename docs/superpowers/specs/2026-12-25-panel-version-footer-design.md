# Show the plugin version in the panel sidebar

## Intent

The sidebar shows the version of the installed plugin, so a person can see what they are running
without opening `/plugin`.

## Design

- `total-recall` links to the public repository and `v<version>` to its releases page.
- A dim, right-aligned `total-recall v<version>` at the bottom of the sidebar's `Overview`, after the command
  buttons. Where there is only the one view, it is at the bottom of that view.
- It sits at the bottom of the pane when the content is shorter than the pane, and follows the
  content when the content is longer. It never takes a fixed row away from the sections.
- The version is the `version` of `.claude-plugin/plugin.json` under `$.plugin.root`, the reading the
  mod API documents. It needs no engine, so it shows while the engine is still downloading.
- A manifest that cannot be read, or has no short well-formed version, draws no footer. A
  prerelease version is shown as it is written.
- Not shown in the line bar, the first-time card, or the `Memory`, `Search`, `Stats` and `Sync`
  views.
- The existing `↑ <version> is available` row under NEEDS ATTENTION is unchanged.
- `docs/panel.md` and the panel row of `AGENTS.md` describe the footer.

## Approaches

Placement:

1. **Overview footer (picked).** Always in the same place and takes no room from live data.
2. End of the status line. Seen without scrolling, but the line is already full and would wrap.
3. A row in `Stats`. No clutter, but hidden behind a tab that older builds do not have.

Footer behaviour: **bottom of the pane (picked)**, over directly under the commands (leaves empty
space below it in a tall pane) and pinned at all times (costs a row, and only the terminal can do it).

Version source: **the plugin manifest (picked)**, over a `version` field in `panel status`, which
reports the engine rather than the plugin and is absent until the engine is downloaded.

## Left to the builder

- How the footer reaches the bottom. The candidate is a `minHeight` of the pane's `scroll.bodyRows`
  with a growing spacer above the footer. It is unproven on both surfaces: check it live in the
  terminal and the desktop app, and see that it adds no scrolling to short content.
- A surface or build where that does not work gets the footer directly under the commands. Say so.
- Layout props newer than the oldest mod build are gated as `canScroll` gates the others.

## As built

The candidate is kept: a `minHeight` on a box inside the one that scrolls, and a growing spacer.
The minimum is `bodyRows` less the header's rows, counted from the tabs and the status line as the
pane's width wraps them (`headerRows`); a fixed 4 scrolled the version away for a long status line.

Checked by eye: at the bottom of the pane in a terminal (with the fixed 4-row header, before
`headerRows`), and in the desktop app with the counted header.
