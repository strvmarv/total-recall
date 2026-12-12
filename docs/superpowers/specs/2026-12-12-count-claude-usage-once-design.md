# Claude Code token usage is counted correctly

Parent: #193, Part 3 (docs/superpowers/specs/2026-12-12-claude-code-panel-design.md)

## Intent

`total-recall usage` and `usage_status` are only worth reading if their numbers are right, and the panel
(Part 4) will put those numbers in front of the person. Today they are not right.

Observed on one machine's transcripts, counting token fields only:

- Claude Code writes several lines for one assistant message, each carrying the same `usage`. The importer
  records one row per line: 692 lines for 266 messages, 2.5 times the real token figure.
- Subagent transcripts are never read. They held about 30% of the real total.
- The daily rollup cuts off in the middle of a day and writes each day with `INSERT OR REPLACE`, so a later
  run replaces a day's total with only the rows that expired since (read in the code, not observed).

## Goals

- One row per assistant message, whether the usage is in a session transcript or a subagent's.
- No day's rolled-up total is ever replaced by a part of it.
- Stored rows that a transcript on disk proves to be extra copies are corrected once.

## Non-goals

- Correcting daily totals already rolled up, rows whose transcript is gone, or usage already sent to Cortex.
- Other hosts' importers. Panel work. A change to which folder the usage import reads.
- An older version still running on the same database: its rollup can still replace a daily total.

## Anti-goals

- Removing a row that no transcript proves to be a copy.
- A second run of the repair or the import changing any number.
- Anything here making `session_start` fail.

## Constraints

- NativeAOT-safe, no reflection. The database schema does not change.
- SQLite and Cortex modes, the two that record usage.

## Approaches

1. **Repair in place and delete the proven copies (chosen).** Each stored row is matched to its transcript
   line; one row per message stays and the rest go. Rows that cannot be matched are not touched.
2. **Move the copies to a side table first.** Reversible, but it needs a schema migration for a table
   nothing reads.
3. **Delete every stored row of the sessions still on disk and import again.** Less code to match rows, but
   it removes rows the transcript does not prove wrong, and still has to match them to avoid sending usage
   to Cortex twice.

The person chose 1 over 2.

## Design

### One row per message

- A message's key (`host_event_id`) is the transcript's `message.id`. A record without one, or with an
  empty one, keeps the line's `uuid`. A line with neither, or with no readable timestamp, is skipped
  (none of these was observed).
- Each token field is the largest value any line of the message carries. Lines can disagree: one message
  observed had a smaller output count on an earlier line, and the last line was the largest.
- The time, model and project are those of the message's first line. The message's day, for the rule below,
  is that line's UTC day.
- A message id found in more than one file is one message. Files are read in ordinal path order, which
  puts a session's file before its subagents'; the message belongs to the session of the first file it is
  read from. A stored row keeps its session.

### One write path

The import's watermark decides only which files are opened. It is set to the time the scan started, so a
file written while the scan runs is opened again. It does not move past the modification time of a file
that could not be read, so that file is tried again.

A message's lines are gathered from every opened file before anything is written for it. Every message then
goes through the same steps:

1. Find the stored `claude-code` rows keyed by the message id or by the `uuid` of any of its lines. The
   earliest is the one that stays.
2. Where there are some, keep that one, key it by the message id, raise each token field that is now larger
   (never lower one), and delete the other rows.
3. Where there are none, add the message, unless its day is rolled up.

The rolled-up-day check, the insert and the Cortex queue entry share one write transaction, as do the
re-key, the raise and the deletes. An interruption cannot leave a stored row that will never be sent, and a
rollup cannot slip between the check and the insert.

So a message caught part-way through being written is completed by a later import, and a line-keyed row
that appears after the upgrade (an older version still running on the same database) is collapsed the next
time its transcript is read.

### Subagent transcripts

Every `.jsonl` file under `<project>/<session>/subagents/`, at any depth, is read like a session
transcript. Its rows belong to `<session>`. Only the flat layout was observed; reading any depth also covers
a nested one. Lines without `message.usage` are ignored, as today.

### Rolled-up days

Neither the import nor the repair adds a row for a host on a UTC day that already has a rolled-up total for
that host. That usage is either already in the total or stays uncounted.

### The daily rollup

- It cuts off at the start of a UTC day, so a day is rolled up whole.
- It adds to a day's existing total and does not replace it. This also completes the half-rolled day an
  existing database already has. A session on such a day can be counted twice in the day's session count.

### The one-time repair

It is one pass of the write path over every transcript on disk, whatever the watermark says. It runs with
the first Claude Code usage import after the upgrade and is then recorded as done.

- It is recorded as done only when the whole pass has finished. An interrupted or failed pass is run again
  at the next `session_start`; running the steps again changes nothing. The rollup does not run until the
  pass is done, so copies are not rolled into a daily total for good.
- A transcript that cannot be read is reported and left alone, and the pass still finishes. The held
  watermark brings it back at the next import. If its rows are old enough to be rolled up before it can be
  read, their copies stay in the total.
- When Claude Code is not detected there is nothing to repair, and the rollup runs as usual.
- It writes one line to stderr with the number of rows kept, deleted and added.

Claude Code deletes old transcripts (30 days by default), which bounds what the pass reads and what it can
correct.

### Cortex

A row is queued for Cortex only when step 3 adds it, so subagent usage never counted before is sent once. Re-keying, raising and deleting send
nothing, and Cortex keeps the figures it was given.

## Testing

C# tests with fixture transcripts: a multi-line message counts once; lines that disagree keep the largest; a
later import raises a row; a line-keyed row written after the repair is collapsed; subagent files are read and belong to their session; a message in two files
counts once; no row is added on a rolled-up day; the repair deletes only proven copies, keeps rows with no
transcript, changes nothing on a second run, and runs again after an interrupted pass; only newly
added messages are queued for Cortex; the rollup cuts on a day boundary and adds to an existing total.

## Documentation

`CHANGELOG.md` and the contributor notes. The changelog says that past figures are corrected only where
transcripts still exist.

## Deviation from the parent design

Additions to the design notes, none of which contradicts them:

- The largest value per token field is kept, and a later import raises a stored row.
- Subagent files are read at any depth under `subagents/`, not only directly in it.
- Proven copies are removed by every import, not only by the one-time repair.
- The watermark selects files, no longer lines, and is the time the scan started.
- The rollup does not run until the repair has finished.

One reading of the parent's acceptance for this part: "no rolled-up day changes" means no daily total is
ever lowered or replaced. A half-rolled day is still completed, as the design notes say.

## Left to the builder

How the repair records that it is done (without a schema change), how writes are grouped into
transactions, how the classes are split, how lines
without usage are skipped cheaply, how rollup rows with no model or project are added up, and the wording of
the log line.
