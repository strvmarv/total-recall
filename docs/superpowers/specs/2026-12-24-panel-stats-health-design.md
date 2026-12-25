# Panel Stats tab: health and payoff

## Intent

The Stats tab mostly repeats the Overview (token use, tier counts). Make it answer two
things the Overview does not: is the store healthy, and is memory earning its keep?

Also rename the `Now` tab to `Memory`.

## Goals

- Show database size and data folder size.
- Show how many warm memories no search has ever returned.
- Show two 14-day sparklines: memories stored per day, searches per day.
- Keep the recall figure and the near-duplicate scan.
- Remove the `TOKENS USED` and `MEMORY` sections from Stats. The Overview keeps both.

## Non-goals

- No size-by-area split: the SQLite bundled with the engine has no `dbstat` table
  (tested on osx-arm64), and an estimate is not worth showing as a measurement.
- No cleanup actions, no token charts, no SVG charts.
- No new MCP tool, and no change to `panel status`.
- No rename of the internal `now` state, files or list keys.

## Approaches

1. **A new read-only command, `panel stats` (chosen).** Run only while Stats is on show,
   so the folder walk and the grouping by day cost nothing otherwise.
2. Extend `panel status`: less code, but every 5-minute refresh pays for it.
3. A new MCP tool: adds to every session's tool list and runs in the server.

## Engine: `total-recall panel stats [--json] [--project-dir <dir>]`

Read-only, as `panel status` (`ReadOnlyDatabase`, no migration, no model, no file created).
Exits 0; each value is `null` on its own when it cannot be read. All projects.

| Key | Value |
|-----|-------|
| `databaseBytes` | `total-recall.db` plus its `-wal` |
| `folderBytes` | sum of file lengths under the data directory; links are not followed |
| `warm` | `{total, neverRecalled}`: warm memories, and those with `access_count = 0` |
| `days` | 14 entries, oldest first, `{date, stored, searched}`, local days ending today; a day with nothing is 0 |

- `stored`: memories now in any tier, by the day of `created_at`. A deleted memory leaves
  its past day.
- `searched`: `retrieval_events` rows with `query_source = 'assistant'`, the same source the
  recall figure scores. The panel's own Search tab is not counted.
- `postgres`: every value is `null`. `cortex`: read from the local database.
- `--project-dir` is accepted so the panel calls both commands alike; it changes nothing.

## Panel

```
STORAGE
database 89 MB · data folder 489 MB

LAST 14 DAYS
stored    ▁▆▂▁▁▄▂▃▄▁▁▁▅█  125
searched  ▁▂▁▁▁▂▂▁▁▁▁▁▆█   18

PAYOFF
used in 43% of 14 searches (7 days)
110 of 145 warm memories never recalled

NEAR-DUPLICATES
[ Look for duplicates ]
```

- Sparklines are block characters on both surfaces, each scaled to its own largest day.
  Zero draws the lowest block; any day above zero draws at least the next one. The number
  after a line is its 14-day total.
- Read when Stats is opened, then by the existing turn-end and minute triggers while it is
  on show, at most once every 5 minutes. One read at a time; `/clear`, `/resume` and a
  reload drop it, as they drop the recall figure.
- While reading: `reading…`. A value that is `null` leaves its line out; a section with no
  line says `not available here`. An engine without the command reads the same way.
- `postgres` and a `(... failed)` storage name run nothing.

## Rename

The tab label `Now` becomes `Memory`, in the panel, its tests, `docs/panel.md` and
`AGENTS.md`.

## Done when

- `panel stats --json` returns the table above, with tests for empty days, a missing
  database, `postgres`, and that nothing is written.
- Stats draws the four sections in the terminal and the desktop app; the old two are gone.
- The tab reads `Memory`.
- `docs/panel.md`, `AGENTS.md` and `PRIVACY.md` (if it lists what the panel reads) match.

## Left to the builder

Byte formatting, the model's shape, and where the reader class lives.
