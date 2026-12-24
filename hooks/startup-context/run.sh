#!/usr/bin/env bash
# total-recall startup memory hook (Claude Code; SessionStart, not on resume or fork, where the
# conversation still holds the memory). It puts the pinned directives and hot memories into the
# session, so that they are there even when the model never calls session_start.
#
# A hook of its own because Claude Code passes a hook's context on whole only up to 10,000
# characters, and session-start/run.sh uses most of that for the instructions.
#
# The engine reports what it can't load. This script reports what the engine can't: that it is
# missing, fails or hangs. It always exits 0 with one JSON object.
set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
payload=$(cat)

# Texts without quotes or backslashes, so they need no JSON escaping.
not_loaded() {
  local tool=session_start
  # After these the server keeps running, and session_start would repeat its first result.
  case $payload in
    *'"source":"clear"'* | *'"source":"compact"'*) tool=session_refresh ;;
  esac
  printf '{"systemMessage":"total-recall: your memory was not loaded into this session: %s.","hookSpecificOutput":{"hookEventName":"SessionStart","additionalContext":"total-recall could not load the pinned directives and memories into this session: %s. The total-recall tool `%s` returns them: call it before you start on the task."}}\n' "$1" "$1" "$tool"
  exit 0
}

output=$(printf '%s' "$payload" | node "$SCRIPT_DIR/run-engine.js" 2>/dev/null)
case $? in
  0) printf '%s\n' "$output" ;;
  3) not_loaded "the total-recall engine is not installed yet" ;;
  4) not_loaded "the total-recall engine took too long" ;;
  *) not_loaded "the total-recall engine failed" ;;
esac
exit 0
