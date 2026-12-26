# Transcript archive upkeep from the Sync tab

Parent: #350, Part 4 (docs/superpowers/specs/2026-12-25-panel-sync-tab-design.md)

## Intent

With the archive on, a person runs its everyday upkeep from the Sync tab instead of typing commands: import past
sessions, embed what waits, and turn the archive off. The steps that are deliberately kept for a terminal are shown as
commands.

## Goals

- `Backfill`, `Embed` and `Turn off` buttons in the `TRANSCRIPTS` section while the archive is on.
- A long run shows that it is running, with progress, and the panel never starts a second one.
- A run another process holds reads as already running; a run that was cut off says so.
- `prune`, `forget` and `embed --rebuild` appear as commands to run in a terminal.

## Non-goals

- Turning the archive on, or any way past a terminal-only gate.
- `embed --retry-failed`, `embed --rebuild`, `rescan`, `reproject`, `unforget`, a backfill host or `--no-embed` choice.
- Stopping a running job from the panel.
- A job that outlives the session.
- Changing what `backfill`, `embed` or `disable` do.

## Approaches

1. **Stream the command** (`$.process.spawn`). No time limit, progress as it happens. The run ends if the panel reloads
   or the session ends; running it again resumes, since unchanged sessions are skipped and the embed lease of a dead
   process is taken over. **Picked by the owner**: a first backfill can take longer than the other approach allows.
2. **Run it as `Sync now` does** (`$.process.run`). Simplest, but ten minutes at most and no progress.
3. **A detached engine job** with a status file. Survives the session, at the cost of a new engine process model and new
   failure cases. Too much for this part.

## Design

### Engine

- `transcripts backfill` and `transcripts embed` accept `--progress json`. With it, stdout carries one JSON object per
  line and nothing else: progress (`sessions` done and total per host; `embed` embedded, total, remaining) and one final
  `end` object with the counts the text output reports (backfill: failed files; embed: embedded, remaining, could not
  embed; backfill also: embedded, remaining and could not embed) and a `state`: `done`, `interrupted`, `busy` (another process holds the
  embed lease) or `failed`, with an optional one-line `reason` taken from the text the command prints today. Without the
  flag, output and exit codes are unchanged; with it, exit codes are the same.
- For backfill, `failed` means the import could not run. A backfill whose import ran is `done` (or `interrupted`): it
  counts failed files, and when the embed step did not run (model not ready, remote provider not allowed, another
  embedder's vectors, an error) it carries `remaining` and the `reason`, or is `busy` when the lease was the reason (a
  call of the builder check).
- `panel sync` adds `archive.running`: true while the embed lease is held and not stale, and, for a holder on this
  machine, its process is alive (the rules `TryAcquireEmbedLease` uses). False when not; null when it cannot be read.
  Read-only: no lease is taken, released or repaired.

### Panel

- Buttons while the archive is on: `Backfill`, `Embed`, `Turn off`, also when the archive needs an upgrade (both
  commands migrate it). With no archive tables yet (`absent`) or counts that cannot be read (`unreadable`), only
  `Turn off`. None with `postgres` storage, or when there is no archive section at all.
- `Backfill` runs `transcripts backfill --progress json` (it embeds afterwards, as the command does); `Embed` runs
  `transcripts embed --progress json`. Both are spawned from a timer, as `Sync now` is, so they outlive the press.
- One job at a time means `Backfill` and `Embed` between themselves: a running one does not block `Sync now` or the
  review answers.
- While a job of this panel runs, `Backfill` and `Embed` are not offered and the section reads `backfilling…` or
  `embedding…` with the latest progress (`150/412 sessions`, `embedded 40 of 178`). Progress is redrawn at most once a
  second. Stream pieces are not lines: the panel buffers to whole lines and ignores a line it cannot read.
- When `archive.running` is true and no job of this panel runs, the section reads `embedding is already running` and
  `Embed` is not offered. `Backfill` stays: its import does not take the lease, and its embed step answers `busy`.
- How a job ended is a line in the section and a toast, in the panel's own words, built from the `end` object; a
  `reason`, in any state, is shown, cleaned of control and bidirectional characters and cut to 200 characters. A process that ends
  without an `end` object reads `backfill did not finish` (or `embed`); run it again.
- After a job ends, the tab reads `panel sync` again.
- **Cut off.** The panel keeps a `running` marker in `$.state`, which a reload keeps, as a value of its own that the
  panel's resets do not clear, beside the module's own handle on the job, which `/clear` and `/resume` keep. Those two
  empty `$.state`, so the marker is written again while the module still holds a job. A marker with no live job means
  the run was cut off: the section says `the last backfill was cut off; press Backfill to continue`, and the marker is
  dropped. If `$.state` turns out not to survive a reload, the builder keeps the marker somewhere that does.
- `Turn off` needs a second press (the same rule as the other second presses, 500 ms or more after the first) and says
  what is stored is kept. It runs `transcripts disable`. It stays available while a job runs, and then says the running
  job will finish. After it, whatever the exit code, the tab reads `panel sync` again. A failure also says
  `did not fully turn off; press Turn off again` while the read still shows it on, and
  `off; the next engine start finishes turning it off` when it shows it off (the command can fail with the setting or the sentinel already
  changed, so the old section could be wrong).
- Under the buttons, with the archive on, the section lists commands to run in a terminal, with the existing `HINT` line:
  `total-recall transcripts prune --older-than 90d`, `total-recall transcripts forget --session <host>:<id>` (or
  `--project <key>`, or `--all`), `total-recall transcripts embed --rebuild`.
- The off state keeps today's lines and gains no button. A job still running when the archive is turned off keeps its
  line there.
- Nothing shown or done reaches the model, and engine text is not logged.
- `docs/panel.md` describes the buttons, the running states and the terminal commands.

## Constraints

- Claude Code 2.1.355 or later, as the tab. The builder confirms `$.process.spawn` is there on that build; if it is
  not, the buttons are not offered below the first build that has it.
- Terminal and desktop both draw the section.
- #354 (Part 3) edits the same panel files; merge `origin/main` before the pull request.

## Deviations from the parent design

- The parent's "Changes. One at a time" is read per kind: one archive job at a time, without blocking sync or review.
- The parent says a failed change leaves the row as it was. `Turn off` re-reads instead, since `disable` can fail after
  changing the setting or the sentinel.

## Testing

- Engine: `--progress json` lines for backfill and embed (done, busy, failed, interrupted), unchanged text output, and
  `archive.running` for a live, dead and stale lease, with nothing written.
- Panel: pure rules for the buttons per archive state, progress and end lines, line buffering; mod tests for one job at
  a time, the second press, a job that dies without an `end`, the cut-off marker, and `Turn off` during a job.
