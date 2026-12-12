# Count Claude Code Usage Once Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Claude Code token usage is counted once per assistant message, includes subagents, survives the daily rollup, and stored copies are corrected once.

**Architecture:** The importer turns transcript files into one record per message. One write path in `UsageEventLog` collapses, raises or adds rows for each record. The indexer runs that path over everything once (the repair), then over modified files. The rollup cuts on a UTC day and adds to existing totals.

**Tech Stack:** C# / .NET 10 NativeAOT, Microsoft.Data.Sqlite, System.Text.Json `JsonDocument`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-12-count-claude-usage-once-design.md`

## Global Constraints

- NativeAOT-safe, no reflection. The database schema does not change (no new migration).
- SQLite and Cortex modes. `CopilotCliUsageImporter` does not change behaviour.
- Never remove a row no transcript proves to be a copy. A second run changes no number.
- Nothing here may make `session_start` fail.
- A row is queued for Cortex only when it is newly added. Re-keying, raising and deleting send nothing.
- The day check, the insert and the Cortex queue entry share one write transaction, as do the re-key, raise and delete.
- Commits are authored by `strvmarv <strvmarv@gmail.com>`, with no `Co-Authored-By` or other AI attribution.
- The spec file is read-only.
- Test command: `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~Usage"` (run `npm ci --ignore-scripts` once first). The test paths below are under `tests/TotalRecall.Infrastructure.Tests/`.

## Review Focus

- `usage_daily` already holding two rows for one key with a NULL model or project: the expiring usage is added once, not to both (Task 1).
- Stored rows keyed by the line ids of a later file than the one a message is first read from: collapsed, never added again or sent to Cortex (Task 3).
- A transcript read while its last line is half written: that line is skipped and a later import completes the message (Task 2).
- A pass that dies part-way, after earlier batches committed: the next run ends in the same state and sends nothing twice (Task 3).
- Another host's rows with the same event id: untouched (Task 3).

---

### Task 1: The rollup keeps every day's total

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Telemetry/UsageDailyRollup.cs`
- Test: `Usage/UsageDailyRollupTests.cs`

**Interfaces:**
- Produces: `UsageRollupResult RollupOlderThan(long cutoffMs)` (signature unchanged).

- [ ] **Step 1: Write the failing tests**, using the file's existing helpers. `D` is a UTC midnight in ms.
  - `Rollup_CutoffMidDay_LeavesThatDayUnrolled`: events at `D-1h`, `D+1h`, `D+23h`; `RollupOlderThan(D+12h)` gives `EventsAggregated == 1`, and both events of day `D` remain.
  - `Rollup_SecondPass_AddsToExistingDayTotal`: a `usage_daily` row for `D` (session_count 1, turn_count 2, input 100, output 10) plus one event on `D` with the same host, model and project (input 5, output 1); after `RollupOlderThan(D+86400000)` there is one row with turn_count 3, input 105, output 11.
  - `Rollup_DuplicateRowsWithNullKey_AddsOnce`: two `usage_daily` rows for `D` with NULL model and project, input 10 each, and one event (input 5, NULL model and project); `SUM(input_tokens) == 25`.
  - `Rollup_NullPlusNull_StaysNull`: existing total with NULL cache_read, expiring event with NULL cache_read; the total's cache_read stays NULL.
  - `Rollup_NullPlusValue_KeepsTheValue`: NULL total plus 5 is 5, and total 5 plus NULL is 5 (two keys).
- [ ] **Step 2: Run the tests.** Expected: the first two and `Rollup_NullPlusValue_KeepsTheValue` fail. The other two pass on the old code and guard the new statements.
- [ ] **Step 3: Implement.** First line of the method: `cutoffMs -= cutoffMs % 86_400_000;`. Replace the `INSERT OR REPLACE` with two statements over the same grouped subquery, inside the existing transaction: an `UPDATE usage_daily ... FROM (...) AS n` that adds `session_count`, `turn_count` and the token columns, matching with `IS` on model and project and touching only the lowest `rowid` of a key; then an `INSERT ... SELECT` for groups with `NOT EXISTS` a matching row. A sum of two NULLs stays NULL. `DailyRowsWritten` is the two row counts added. Correct the file header comment.
- [ ] **Step 4: Run the tests.** Expected: all `Usage` tests pass.
- [ ] **Step 5: Commit** `Roll usage up by whole days and add to a day's total`.

---

### Task 2: The importer yields one record per message

**Files:**
- Create: `src/TotalRecall.Infrastructure/Usage/UsageScan.cs`
- Modify: `src/TotalRecall.Infrastructure/Usage/ClaudeCodeUsageImporter.cs`
- Test: `Usage/ClaudeCodeUsageImporterTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record UsageMessage(UsageEvent Event, IReadOnlyList<string> LineIds);
public sealed record UsageScan(
    IReadOnlyList<UsageMessage> Messages, long NextWatermarkMs, IReadOnlyList<string> UnreadableFiles);
public interface IMessageUsageImporter : IUsageImporter
{
    Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct);
}
```
- `ClaudeCodeUsageImporter(string? projectsDir = null, Func<long>? nowMs = null) : IMessageUsageImporter`. `ScanAsync` yields `ScanMessagesAsync(...).Messages[i].Event`. `Event.HostEventId` is the message key.

- [ ] **Step 1: Write the failing tests** (write transcript lines from the test into the temp projects folder).
  - `ScanMessages_ManyLinesOfOneMessage_YieldOneWithTheLargestValues`: two lines, `message.id` `msg_1`, uuids `a`, `b`, output 2 then 40: one message, `HostEventId == "msg_1"`, `OutputTokens == 40`, `LineIds` = `a`, `b`, `TimestampMs` of the first line.
  - `ScanMessages_SubagentFiles_BelongToTheParentSession`: files `<proj>/S1/subagents/agent-x.jsonl` and `<proj>/S1/subagents/workflows/wf_1/agent-y.jsonl`: both messages have `SessionId == "S1"`.
  - `ScanMessages_MessageInSessionAndSubagentFile_IsOne`: same `message.id`, different uuids, output 2478 in `<proj>/S1.jsonl` and 2 in the subagent file: one message, output 2478, both uuids in `LineIds`, `SessionId == "S1"`.
  - `ScanMessages_KeyFallsBackToUuid`: a line with no `message.id` and one with `""` are keyed by their uuids; a line with neither, and a line with no readable `timestamp`, are skipped.
  - `ScanMessages_HalfWrittenLastLine_IsSkipped`: one whole line then a truncated one: one message.
  - `ScanMessages_WatermarkSelectsFilesNotLines`: file A modified before `sinceMs`, file B after it with a message timestamped before `sinceMs`: only B's message, and it is returned. Replace `ScanAsync_Watermark_SkipsOlderEvents` with this.
  - `ScanMessages_NextWatermark_IsTheScanStart`: `nowMs: () => 5000` gives `NextWatermarkMs == 5000`.
  - `ScanMessages_UnlistableFolder_HoldsTheWatermarkAtSince` (skip on Windows): `File.SetUnixFileMode(folder, UnixFileMode.None)`, restored in `finally`; with `sinceMs` 100 the folder is in `UnreadableFiles`, `NextWatermarkMs == 100`, and other folders' messages are returned.
  - `ScanMessages_NonObjectLine_IsSkipped`: a line `[1,2]` before a valid one: one message.
  - `ScanMessages_UnreadableFile_IsReportedAndHoldsTheWatermark`: hold one file open with `FileShare.None`, mtime 1000, `nowMs` 5000: `UnreadableFiles` has it, `NextWatermarkMs == 1000`, the other file's messages are returned.
- [ ] **Step 2: Run the tests.** Expected: compile failure, `ScanMessagesAsync` is not defined.
- [ ] **Step 3: Implement.** Files: each project folder's `*.jsonl`, plus `*.jsonl` at any depth under each `<session>/subagents/`; keep those with `mtime >= sinceMs`; read in ordinal order of full path; open with `FileShare.ReadWrite`. Read `nowMs` before listing. Aggregate by key in a dictionary that keeps first-seen order: time, model, project, branch and session from the first line read; each token field the maximum of its non-null values. `SessionId` is the folder above `subagents`, else the file name. Catch `IOException` and `UnauthorizedAccessException` per file and per folder listing. The `<synthetic>` skip stays; also skip a line whose root is not a JSON object (`TryGetProperty` would throw). `TurnIndex` is the message's first-seen ordinal within its file (0, 1, ...); `ServiceTier` and `ServerToolUseJson` are the first non-null value.
  A project folder or `subagents` folder that cannot be listed goes into `UnreadableFiles` and makes `NextWatermarkMs = sinceMs`, so the watermark does not advance past files nobody saw. A failure to list the projects root propagates. Update the file header comment.
- [ ] **Step 4: Run the tests.** Expected: all `Usage` tests pass.
- [ ] **Step 5: Commit** `Read Claude Code usage as one record per message, subagents included`.

---

### Task 3: One write path, the one-time repair and the guard on the rollup

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Telemetry/UsageEventLog.cs`, `src/TotalRecall.Infrastructure/Usage/UsageIndexer.cs`, `CHANGELOG.md`, `AGENTS.md`
- Test: `Usage/UsageEventLogTests.cs`, `Usage/UsageIndexerTests.cs`

**Interfaces:**
- Consumes: `UsageMessage`, `UsageScan`, `IMessageUsageImporter` (Task 2).
- Produces: `long? UsageWatermarkStore.GetLastIndexedTsOrNull(string host)` (null when the host has no row; add it in `Telemetry/UsageWatermarkStore.cs`);
- Produces: `public sealed record UsageApplyResult(int Kept, int Removed, int Added);` and `UsageApplyResult UsageEventLog.ApplyMessages(IReadOnlyList<UsageMessage> messages, Action<UsageEvent>? onAdded = null)`.

- [ ] **Step 1: Write the failing `ApplyMessages` tests.**
  - `Apply_StoredLineRows_CollapseToOneKeyedByMessage`: rows `u1` (ts 10, output 2), `u2` (ts 11, output 40); apply `m1` with `LineIds` `u1`,`u2`: one row, `host_event_id == "m1"`, `ts == 10`, output 40; `Kept 1, Removed 1, Added 0`; `onAdded` not called.
  - `Apply_RowsUnderALaterFilesLineIds_AreNotAddedAgain`: row `s9`, message `m1` with `LineIds` `p1`,`s9`: one row keyed `m1`, `Added 0`.
  - `Apply_StoredRow_RaisesAndNeverLowers`: stored output 40; applying 10 keeps 40, applying 50 gives 50; a NULL field takes the value.
  - `Apply_RolledUpDay_AddsNothing`: a `usage_daily` row for the message's host and UTC day: `Added 0`, `usage_events` empty.
  - `Apply_NewMessage_IsAddedOnce`: first apply `Added 1` and `onAdded` called once; second apply `Added 0`, not called.
  - `Apply_OtherRows_AreUntouched`: a `claude-code` row no message names, and a `copilot-cli` row with id `u1`, are unchanged.
  - `Apply_QueueFailure_LeavesNoHalfWrittenMessage`: `onAdded` throws: the call throws, that message has no row.
  - `Apply_DiesInALaterBatch_RerunEndsTheSameAndQueuesOnce`: 250 new messages, `onAdded` enqueues into a real `SyncQueue` and throws on message 230: 200 rows and 200 queue items remain; a second apply leaves 250 rows and 250 queue items.
- [ ] **Step 2: Run the tests.** Expected: compile failure.
- [ ] **Step 3: Implement `ApplyMessages`.** Batches of 200 messages. Each batch runs `BEGIN IMMEDIATE` / `COMMIT` (`ROLLBACK` on any exception, then rethrow) **as SQL commands, not `_conn.BeginTransaction()`**: `SyncQueue.Enqueue`, called by `onAdded` on the same connection, sets no `Transaction` and Microsoft.Data.Sqlite would reject it. Per message: select rows with this host and `host_event_id IN (key, LineIds...)` ordered by `ts, id`. If any, delete all but the first, then set its `host_event_id` to the key and each token column to the larger of stored and new (NULL only when both are NULL). Else, unless `usage_daily` has a row for the host and `day_utc = (ts / 86400000) * 86400`, call `InsertOrIgnore` and `onAdded`.
- [ ] **Step 4: Run the tests.** Expected: the `ApplyMessages` tests pass.
- [ ] **Step 5: Write the failing indexer tests.** Add a fake `IMessageUsageImporter`.
  - `Run_FirstMessagePass_ReadsEverythingAndRecordsIt`: the `claude-code` watermark preset to 500; the first run scans with `sinceMs == 0`; then the `claude-code` watermark is raised to 999999 (as an older version would) and the second run still scans with the first scan's `NextWatermarkMs`; stderr has one `usage repair:` line, on the first run only.
  - `Run_FailedPass_IsNotRecordedAndNothingIsRolledUp`: the scan throws; an event older than the retention stays in `usage_events`; the next successful run scans from 0 and rolls it up.
  - `Run_UndetectedMessageImporter_DoesNotBlockTheRollup`.
  - `Run_WithSyncQueue_QueuesOnlyAddedMessages`: a stored line row and one new message: one queue item.
  - `Run_RealTranscripts_SecondRunChangesNothing`: a real `ClaudeCodeUsageImporter` over a temp folder with a multi-line message and a subagent file, stored per-line rows seeded: after run 1 there is one row per message; after deleting the repair record and running again, the rows are identical and the queue did not grow.
- [ ] **Step 6: Run the tests.** Expected: the new indexer tests fail.
- [ ] **Step 7: Implement in `UsageIndexer`.** For an `IMessageUsageImporter`, the `usage_watermarks` host `"__repair__:" + HostName` is both the importer's watermark and the record that the repair ran: scan from its value, or from 0 while the row does not exist. Then `ApplyMessages`, queueing `UsageSyncPayload.Event` in `onAdded`; then write `NextWatermarkMs` to that row (it may move back, and may be 0). Also write the plain `HostName` row, which only older versions read, as the larger of its current value and `NextWatermarkMs`: it only moves forward, so they do not rescan old lines. When the row did not exist before the run, log `total-recall: usage repair: kept {Kept}, removed {Removed}, added {Added} rows`. Log each unreadable path. Skip the rollup (and do not set its timestamp) while any detected `IMessageUsageImporter` has no such row. Other importers keep the current path. The existing per-host `catch` stays.
- [ ] **Step 8: Docs.** Add `## Unreleased` / `### Fixed` above `## 4.9.0` in `CHANGELOG.md`: one bullet saying Claude Code usage was counted once per transcript line and left out subagents, that the daily rollup could lose part of a day, that the first session start corrects stored usage where the transcript still exists (totals already rolled up and data already sent to Cortex stay), ending `(#197)`. Add one `WHERE TO LOOK` row to `AGENTS.md` for the usage import, repair and rollup naming the four source files.
- [ ] **Step 9: Run the tests.** Expected: all `Usage` tests pass.
- [ ] **Step 10: Commit** `Correct stored Claude Code usage once and keep it correct`.
