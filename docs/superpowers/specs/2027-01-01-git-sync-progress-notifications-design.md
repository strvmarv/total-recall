# Git sync: progress at session start (milestone 3 of #93)

Parent design: `2026-11-15-git-sync-design.md`, "Time and progress". This file says what milestone 3
builds and where it departs from that section.

## Intent

A sync at `session_start` can take up to `session_start_max_seconds` (20). During that time the person
sees nothing, and a sync that has no chance of finishing still uses the whole wait. Two changes:

1. **Live progress:** the server sends MCP `notifications/progress` while `session_start` waits.
2. **Early hand-over:** at `session_start_soft_seconds` (10), a sync that its measured rate shows cannot
   finish before the ceiling is left to run in the background.

## Approaches

How a handler learns the progress token (`IToolHandler.ExecuteAsync` cannot see request `_meta`):

- **An opt-in interface only `session_start` implements (picked).** The server passes it a progress sink.
  The other tools are untouched, and another tool can opt in later.
- A per-call context on every handler's signature: explicit, but edits every handler for one user.
- An ambient async-local: smallest diff, but invisible and easy to lose across background work.

## Live progress

- The token is `params._meta.progressToken` of the `tools/call`, a string or a number, echoed back with
  the same JSON type. No token, or any other type: no notifications, and nothing else changes.
- Only `session_start`. Not `session_end`, `sync_review` or the CLI, which keep what they print today.
- Notifications are sent only while the call waits for the sync: none before this call has waited 2 seconds
  (so the usual "nothing new" start sends none), then at most one every 2 seconds, and none once the
  result has been written. A sync mode of `off` or `background` sends none.
- `progress` is a number that rises with each notification of the call (MCP requires it; the sync's own
  counts restart with each stage). No `total` is sent.
- `message` is one line: "Syncing memories: " followed by what the run is doing:
  - starting (before the run has reached a phase: the runner's own checks and setup);
  - waiting for another sync run;
  - checking for changes;
  - fetching, with objects received of the total and the size received when git has reported them
    ("fetching 81 of 180 objects, 3.1 MiB");
  - applying, with entries done of the total ("applying 120 of 480 entries");
  - sending changes (the push, which has no counts; the run enters this uncounted step before it);
  - plus ", about N s left in this step" when the current stage has a measured projection (below).
- The message holds counts and sizes only: no memory text, machine name, repository address or git output.
- Sending is best effort: a failed write is ignored and never fails the call or the sync.
- Server messages are written one at a time, so a notification can never split or interleave with a
  response.
- The shim already forwards engine messages to the host; a test pins that for a progress notification.
- The stderr lines stay as they are.

## Which counts are used

A phase has several counted sub-steps (git counts, compresses, receives and resolves; the apply reads
records and then applies entries), and their counts restart. Only two give counts in messages,
projections and hand-over:

- the **download**: git's "Receiving objects", or "Unpacking objects", which git prints instead for a
  small fetch (fewer than `transfer.unpackLimit` objects, 100 by default). Both are the same stage;
- the apply's **"applying entries"**.

Every other sub-step shows plain "fetching" or "applying" with no projection, so a slow one never hands
over early; the stall limit and the ceiling cover it. The progress snapshot therefore also says which
sub-step is running, and when it first reported and with what count. The counts reset when the
sub-step changes, so one sub-step's numbers are never shown for another.

## Early hand-over

- A **projection** exists when the running sub-step is one of the two above, has a total, has done more
  than at its first report but less than the total, and first reported at least 2 seconds ago. Time
  left = (total - done) × time since the first report ÷ (done - count at the first report).
- At or after the soft limit, while the run is still going: hand over to the background when the
  projection says the current stage **alone** would end after the ceiling. The stages after it are not
  estimated, so the rule never hands over a sync that could have finished in time on the projection's
  own numbers.
- No projection (lock, check, no total yet): as today, wait until the stall limit or the ceiling.
- The stall limit, the ceiling, the `background` mode and the ten-minute pause after a network failure
  are unchanged. The run itself is never cancelled, and the held apply behaves as for any hand-over.
- The smoke test rule is unchanged: it is deferred when the wait reached the soft limit, which every
  early hand-over does.
- The result's `sync` block for an early hand-over has `state: "continuing"`, `reason`
  ("slow connection" during fetch, "many changes" during apply), and `etaSeconds`, the projected time
  left **of that stage**, in whole seconds. It is an estimate for that stage only: the
  real time can be shorter or longer, and later stages add to it. `etaSeconds` is null
  for every other outcome.
- The startup instructions (`skills/commands/SKILL.md`, `skills/using-total-recall/SKILL.md`,
  `.kiro/steering/total-recall.md`) add to their `sync` bullet: "If its state is `continuing`, say why
  if a reason is given, and that `etaSeconds`, when present, estimates the current step only and later steps add to it." The
  `session_start` tool description says the same of `etaSeconds`.
- The block's `remaining` (entries still to apply) is filled only during "applying entries" and is
  null otherwise; today it would also count records not yet read.

## Departures from the parent design

- No "3.1 of 5.4 MB": git reports no total size, only objects and the bytes received.
- The reason during apply is "many changes", not "slow connection": the time is spent embedding locally.
- Notifications are not sent for a run that ends within 2 seconds.
- The server advertises protocol `2024-11-05`, whose progress notification has no `message` field (MCP
  added it in 2025-03-26). The field is sent anyway; a host that follows only the older protocol
  ignores it and sees the rising number alone. The protocol version is not changed here.
- `bytesPerSecond` is not part of any output.
- With no projection at the soft limit the wait continues to the stall limit or the ceiling; the parent
  would hand over at the soft limit.

## Non-goals

- Making a host display the notifications. Whether one does is the host's choice and has not been tried
  on any host; the `sync` block and the instructions remain how the person is told.
- Progress for other tools, cancellation (`notifications/cancelled`), or new settings.
- Estimating the whole sync.

## Constraints

- NativeAOT: JSON through the source-generated context; no format strings in F#.
- The projection and message rules are pure functions in `TotalRecall.Core`, tested without a clock.
- Tools, their schemas and `catalog.json` are unchanged unless a description changes; then the catalog is
  regenerated.
