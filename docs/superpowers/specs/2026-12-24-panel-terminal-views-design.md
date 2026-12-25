# The panel's Now and Stats views and usage bars in the terminal

## Intent

Bring to the terminal sidebar what was added for the desktop app: the `Now` view, the `Stats` view and the usage bars on `Overview`.

## Goals

- The terminal sidebar has the `Overview`, `Now` and `Stats` tabs. `Now` and `Stats` do what they do on the desktop, including open, pin, unpin, forget and the duplicate search.
- The terminal's `Overview` has the `context`, `5h` and `7d` bars.

- Added after main gained it (#335), at the person's choice: the terminal has the `Search` view too.
- A narrow terminal warns above a shorter `Confirm forget` that a delete reaches every machine.

## Non-goals

- The `RUNNING` section stays desktop only.
- The line bar and the `widget` seat do not change.
- Separate compact layouts for the terminal.
- The desktop's thin lines: the terminal keeps character rules and framed buttons.

## Approaches

1. **Reuse the desktop views** (chosen). The terminal calls the same drawing code with its own styling; layout is fixed only where a narrow sidebar needs it. Least code, one behaviour to test. Risk: `Now` may look busy in a narrow column.
2. Reuse the views, each surface remembering its own tab. A little more code for a case that needs both apps attached.
3. Compact terminal layouts. Fit better, but every later view change is made twice.

## Design

- `hooks/panel/register.tsx` builds the views for the terminal as well as the desktop. The thin-line flag is true for the desktop only; the bars have their own flag, so the two are no longer one value.
- The selected tab stays one value per session: with both apps attached, switching in one switches the other.
- As on the desktop, the tabs are at the top and the command buttons, with their longer labels, end `Overview` (builder's call, follows from reuse).
- The person can resize the terminal sidebar, so no layout assumes a width. Text wraps, rules follow the pane's current columns, and resizing keeps the selected tab and the open row.
- The bars keep the version gate (Claude Code 2.1.355). Whether the terminal draws them well is checked live.
- Reads keep today's rules: only for the view on show and a placed pane. `Look for duplicates` still runs only on a press.
- `docs/panel.md` and `AGENTS.md` are updated to match.

## Testing

`claude plugin test` cases that assert the terminal tree is unchanged are changed to expect the views and bars; cases added for terminal tab switching and a row action. Then a live check in a fullscreen terminal at 110 and 144 columns or more: tabs switch, a memory opens, pins, unpins and is forgotten, long text stays inside the sidebar, the bars draw. Then drag the sidebar narrower and wider on each view, with a row open: nothing is cut off or left at the old width. A `claude plugin test` case draws the views at two widths.

## Left to the builder

Small layout fixes the live check shows to be needed.
