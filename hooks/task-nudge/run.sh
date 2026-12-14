#!/usr/bin/env bash
# total-recall task-tools line (Claude Code; SessionStart, every source). The panel shows the tasks of
# task_create and task_update (#229). A hook of its own because session-start/run.sh's output is too
# long to reach the model whole. Builtins only, reads nothing, always exits 0.
printf '%s\n' "{\"hookSpecificOutput\":{\"hookEventName\":\"SessionStart\",\"additionalContext\":\"For work of several steps, when you have no task tool of your own, track it with total-recall's task_create and task_update, so the person can follow it in the panel. A subagent only updates tasks it was given.\"}}"
exit 0
