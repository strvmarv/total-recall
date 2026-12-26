# RUNNING sort implementation plan

**Goal / Spec:** `docs/superpowers/specs/2026-12-25-panel-running-sort-design.md`

**Review focus:** no `startTime` on an older build; a task repeated across stops keeps its stamp; a busy
child under an ended parent; a busy parent with many ended children at the cap.

## Task 1
- `hooks/panel/agents-logic.js`: agents carry `startedAt`; `backgroundOf(tasks, before = [], now = 0)`
  keeps `id` and `startedAt`; `runningOf` sorts and caps.
- `hooks/panel/agents.ts`: `keepBackground` passes `$.clock.now()`. `types/index.d.ts`: the new fields.
- Tests first in `hooks/panel/agents-logic.test.js`; then `npm run test:shim` and `claude plugin test`.
- `docs/panel.md#running-desktop`.
