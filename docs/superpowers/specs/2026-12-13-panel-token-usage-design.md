# The sidebar shows token usage for today, 7 days and 30 days

Parent: #193, Part 4 (docs/superpowers/specs/2026-12-12-claude-code-panel-design.md)

## Goal

A person using total-recall in Claude Code reads, in the sidebar, how many tokens went in and out today, in the last 7 days and in the last 30 days, without running a command. The numbers must be right and recent enough to mean something: today's figure includes the session the person is working in.

The usage import runs only when a session starts. In a long session nothing done since then is counted, so "today" can read 0 after a day of work. This part therefore also runs the import again while a Claude Code session is open.

## Non-goals

- Live token usage. Numbers lag by a few minutes.
- Token figures on the line bar, per host, per project or per model, and any cost in money.
- Refreshing usage in other hosts, or for any importer other than Claude Code's.
- A setting to change or turn off the refresh.
- Changing how usage is read from transcripts, stored or rolled up.

## What the person sees

```
TOKENS USED         in      out
today             1.2M      38k
7 days            196M     1.1M
30 days           208M     1.3M
counted 3m ago
```

The section sits after KNOWLEDGE and before TASKS. It is absent when there is nothing readable. The line bar does not change.

## Engine: `panel status`

`total-recall panel status --json` gains one key, `tokens`, always present:

```json
"tokens": {"today": {"in": 0, "out": 0}, "week": {"in": 0, "out": 0}, "month": {"in": 0, "out": 0}, "countedAt": 1797100000000}
```

- The figures come from the query `total-recall usage` uses (`UsageQueryService`: stored events plus rolled-up days), over all hosts, so the two agree for the same window.
- `in` is input plus cache writes plus cache reads. `out` is output.
- `today` runs from local midnight to now. `week` and `month` are the last 7 and 30 times 24 hours.
- `countedAt` is when the Claude Code usage import last completed (Unix milliseconds, from the `claude-code` watermark row), or `null` when it never has.
- `tokens` is `null` when usage was never counted on this database, when the usage tables are missing or unreadable, and in `postgres` mode. Counted means a watermark row other than `__rollup__` exists; the rollup writes its own row even when no importer found anything.
- A window that holds no event, and either began after `countedAt` or has no `countedAt` to compare with, has `in` and `out` `null`: nothing was counted in it, so its total is unknown, not zero. Typically that is `today` on the first read after midnight. A window with stored events shows their totals.
- Otherwise a window with no events is `0` in and `0` out. A window that has events but no input figure at all (some hosts record output only) has `in` `null`; the same rule holds for `out`.
- The command stays read-only: no write, migration or new file.

The plain-text summary gains one line per window and the time of the count, or `tokens: unavailable`.

## Engine: refresh during the session

While `total-recall serve` runs, it imports Claude Code usage again every 5 minutes.

- **Where:** the storage modes that keep usage locally (`sqlite`, `git`, `cortex`). Not `postgres`, and not from the `ui` or other commands.
- **Who:** only when the session's host is Claude Code, as `CurrentHost` reports it (recorded by `session_start`, else `TOTAL_RECALL_HOST`). It is checked at each tick, so the first ticks before `session_start` do nothing.
- **Known gap (builder's call):** the host is held in memory. A server process that was restarted in mid-session (the shim after an engine crash, or the host reconnecting or reloading the plugin) knows no host until `session_start` is called again, and neither does one whose model never called it. The refresh is off until then, and the age line shows how old the figures are. Closing the gap would change the shim every host shares.
- **What:** the Claude Code importer only, through `UsageIndexer`. No rollup.
- **How:** in the background on its own database connection, which the event log, the watermark store and the Cortex queue all share (events are queued inside the import's write transaction, so a queue on another connection would block and roll the batch back). Never on a request or startup path. The first run is one interval after start, because `session_start` already imports. One refresh at a time in a process.
- **Cortex:** events found by a refresh are queued for Cortex exactly as those found at `session_start` are. A refresh that did not queue them would lose them, since an already stored event is never queued later.
- **Failure:** logged and retried at the next tick. It never ends the server or fails a request. A successful refresh prints nothing: `UsageIndexer` gains a quiet mode that drops its progress lines and still logs failures.
- **Shutdown:** the timer is cancelled and the server waits a few seconds at most for a running refresh.

Running it beside `session_start`'s import or another session's server is safe: events are keyed by message id, a repeat keeps the larger counts, and writes are short immediate transactions.

A refresh can read a message while Claude Code is still writing it. The next refresh raises the stored counts, but Cortex keeps the figure sent first, so it can under-report such a message. Accepted: of 2,971 messages measured, none had a first line below its final figure, though Part 3 once observed one.

## Mod

- `parseStatus` takes `tokens`; a missing or half-formed value is `null`.
- `sidebarModel` adds the `tokens` section when `tokens` is not `null`: title `TOKENS USED`, column heads `in` and `out`, three rows with right-aligned columns that fit the 34-column pane, and the age line. An unknown cell is `—`. The age line is left out when `countedAt` is `null`.
- Numbers: below 1,000 as they are; then `k`, `M`, `B`, with one decimal below 10 of a unit and none from 10. A value that rounds to 1,000 of a unit takes the next one (`999,999` is `1.0M`).
- Age: `counted <n>m ago` under an hour, then `<n>h`, then `<n>d` from 48 hours.
- While the sidebar shows, its minute timer also reads the status again once the answer shown is 5 minutes old, so a long turn or an idle stretch does not freeze the figures or the age line. Otherwise the status is read when it was before. (builder's call)

## Approaches

For keeping the figures current:

1. **A timer in the MCP server (chosen).** The server already writes the database and knows the host. Costs one short background scan per interval.
2. **The mod runs an import command at the end of a turn.** Refreshes exactly when something happened, but makes the panel write to the database by being visible, which the parent design rules out.
3. **Import when a total-recall tool is called.** No timer, but irregular: a session that calls no memory tool never refreshes, and tool calls get slower.

Reading every transcript on the measuring machine (134 files, 238 MB) took half a second, and a refresh reads only files changed since the last one.

## Deviation from the parent design

- The parent lists live token usage as a non-goal, "as of the engine's last usage import". That still holds, but the engine now imports during a Claude Code session too. Chosen by the person.
- The server gains a periodic write in Claude Code sessions. Other hosts behave as before.
- Part 4's scope was the status values and the section. The refresh widens it, and it takes effect with the engine, not with the switched-off mod, so it does not wait for Part 7.
- The section has a `counted … ago` line that the mockup does not.
- The parent reads the status at session start, on prompts and at turn ends. The sidebar now also reads it on a timer.

## Testing

- C#: `panel status` tokens over seeded events either side of local midnight and of the 7 and 30 day limits, with rolled-up days, output-only rows, never counted, only the rollup's row, a last count older than a window, both with and without events in it, missing tables and `postgres`; the database stays byte-identical.
- C#: the refresh with an injected delay (no real waiting): runs for a Claude Code host only, not before one interval, never twice at once, continues after a failure, queues for Cortex, and stops on dispose.
- Node: parsing, the section, number and age formatting.
- Plugin tests: the timer reads the status again only while the sidebar shows and only once the answer is 5 minutes old.
- `claude plugin validate` and `claude plugin test`.
- Live check in a real terminal with a locally published engine and a scratch database: the section shows, its figures match `total-recall usage`, and they rise during a session without a restart.

## Documentation

`AGENTS.md` gets the refresh and the `tokens` key. `CHANGELOG.md` notes that usage is now also counted during a Claude Code session, which anyone running `total-recall usage` sees. Panel user documentation stays with the last part.

## Left to the builder

The names of the new types, where the timer is composed, how the column layout is drawn, and timeouts.
