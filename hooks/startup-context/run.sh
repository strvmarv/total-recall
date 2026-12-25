#!/usr/bin/env bash
# total-recall startup memory hook (Claude Code; SessionStart). It puts the pinned directives and
# hot memories into the session, so that they are there even when the model never calls
# session_start, and asks for a session_start call that doesn't return them again. On resume and
# fork the conversation still holds the memory, so there it only asks.
#
# A hook of its own because Claude Code limits the length of a hook's context, and
# session-start/run.sh uses most of that for the instructions.
#
# The engine reports what it can't load. This script reports what the engine can't: that it is
# missing, fails or hangs. It always exits 0 with one JSON object.
set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
payload=$(cat)

# Texts without double quotes or backslashes, so they need no JSON escaping. The text for the model is
# the one of StartupOutput.cs, which says why it is so firm and what would make that unnecessary.
not_loaded() {
  local tool=session_start
  case $payload in
    # No memory was to be loaded.
    *'"source":"resume"'* | *'"source":"fork"'*) printf '{}\n'; exit 0 ;;
    # The server keeps running, and session_start would repeat its first result.
    *'"source":"clear"'* | *'"source":"compact"'*) tool=session_refresh ;;
  esac
  printf '{"systemMessage":"total-recall: your memory was not loaded into this session: %s.","hookSpecificOutput":{"hookEventName":"SessionStart","additionalContext":"total-recall could not load the pinned directives and memories into this session: %s. Before you reply or do anything else, whatever the user'"'"'s message asks, call the total-recall tool `%s`. It returns them, and runs maintenance that nothing else does."}}\n' "$1" "$1" "$tool"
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
