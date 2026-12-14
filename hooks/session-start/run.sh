#!/usr/bin/env bash
# total-recall SessionStart hook
# Injects skill instructions AND triggers automatic session_start

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PLUGIN_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
SKILL_FILE="$PLUGIN_ROOT/skills/commands/SKILL.md"

if [ ! -f "$SKILL_FILE" ]; then
  exit 0
fi

SKILL_CONTENT=$(cat "$SKILL_FILE")

# Escape string for JSON embedding using bash parameter substitution.
# LC_ALL=C: macOS's bash 3.2 takes seconds over a long multibyte string; only ASCII is replaced, so
# the bytes are the same.
escape_for_json() {
    local LC_ALL=C
    local s="$1"
    s="${s//\\/\\\\}"
    s="${s//\"/\\\"}"
    s="${s//$'\n'/\\n}"
    s="${s//$'\r'/\\r}"
    s="${s//$'\t'/\\t}"
    printf '%s' "$s"
}

# Claude Code passes a hook's context on whole only up to 10,000 characters; past that the model sees
# a short preview (#231). So it gets the text before "## Commands" and a pointer to the rest, which
# loading the skill shows. A file without that heading, and every other host, gets the whole text.
instructions=$SKILL_CONTENT
if [ -z "${CURSOR_PLUGIN_ROOT:-}" ] && [ -n "${CLAUDE_PLUGIN_ROOT:-}" ] && [ -z "${COPILOT_CLI:-}" ]; then
  instructions=${SKILL_CONTENT%%$'\n## Commands'*}
  if [ "$instructions" != "$SKILL_CONTENT" ]; then
    instructions+=$'\n'"The command reference is in the /total-recall:commands skill. Load it before you act on a request to forget, pin, ingest, configure or run any other total-recall command, however the user words it."
  fi
fi

# Wrap with plain framing — the session_start directive is embedded in the skill content itself
# Avoid XML-like tags (<IMPORTANT>) as some hosts strip them from hook output
session_context=$(escape_for_json "$instructions")

# Platform-aware JSON output:
# - Cursor: additional_context (snake_case)
# - Claude Code: hookSpecificOutput.additionalContext (nested)
# - Copilot CLI / others: additionalContext (top-level, SDK standard)
if [ -n "${CURSOR_PLUGIN_ROOT:-}" ]; then
  printf '{\n  "additional_context": "%s"\n}\n' "$session_context"
elif [ -n "${CLAUDE_PLUGIN_ROOT:-}" ] && [ -z "${COPILOT_CLI:-}" ]; then
  # What's-new notice (Claude Code only): whats-new.js prints ONE JSON string literal or nothing.
  # It has its own 2.5 s deadline; `timeout 4` (GNU coreutils only: Windows' TIMEOUT.EXE is not it)
  # is the backstop. Under `set -e` any failure must leave the output exactly as it was without it.
  notice=""
  if timeout --version >/dev/null 2>&1; then
    notice=$(timeout 4 node "$PLUGIN_ROOT/hooks/session-start/whats-new.js" 2>/dev/null) || true
  else
    notice=$(node "$PLUGIN_ROOT/hooks/session-start/whats-new.js" 2>/dev/null) || true
  fi
  # Accept only one line that starts and ends with a double quote (at least 3 characters).
  case "$notice" in
    *$'\n'*|*$'\r'*) notice="" ;;
    \"?*\") ;;
    *) notice="" ;;
  esac
  if [ -n "$notice" ]; then
    printf '{\n  "systemMessage": %s,\n  "hookSpecificOutput": {\n    "hookEventName": "SessionStart",\n    "additionalContext": "%s"\n  }\n}\n' "$notice" "$session_context"
  else
    printf '{\n  "hookSpecificOutput": {\n    "hookEventName": "SessionStart",\n    "additionalContext": "%s"\n  }\n}\n' "$session_context"
  fi
else
  printf '{\n  "additionalContext": "%s"\n}\n' "$session_context"
fi

exit 0
