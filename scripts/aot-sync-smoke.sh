#!/bin/sh
# Smoke-test git sync with a published NativeAOT binary (#223).
#
# The unit tests run on the JIT. NativeAOT has no code for generic instantiations nobody asked
# for at compile time, so a path that works there (F# format strings did) can fail only in the
# published binary. This script runs the binary through git sync and fails on an unexpected exit
# code and on any output holding "missing native code" or "Unhandled exception".
#
# Usage: sh scripts/aot-sync-smoke.sh <published-binary>
#
#   dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r <rid> \
#     -p:PublishAot=true -o <dir>
#   sh scripts/aot-sync-smoke.sh <dir>/total-recall
#
# Needs git, sqlite3 and the embedding model (sh scripts/fetch-bge-small.sh). Everything happens
# in one temporary directory: each "machine" has its own HOME, TOTAL_RECALL_HOME and git config,
# the remote is a local bare repository, and nothing uses the network. The caller's git environment
# is dropped, so a run from a git hook cannot write into the repository the hook belongs to.
set -eu

if [ $# -ne 1 ] || [ ! -x "$1" ]; then
  echo "usage: sh scripts/aot-sync-smoke.sh <published-binary>" >&2
  exit 2
fi
for tool in git sqlite3; do
  command -v "$tool" >/dev/null 2>&1 || { echo "aot-sync-smoke: $tool is required" >&2; exit 2; }
done

REPO=$(cd "$(dirname "$0")/.." && pwd)
PUBLISH=$(cd "$(dirname "$1")" && pwd)
EXE=$(basename "$1")
TMP=$(mktemp -d "${TMPDIR:-/tmp}/aot-sync-smoke.XXXXXX")
TMP=$(cd "$TMP" && pwd -P)
trap 'rm -rf "$TMP"' EXIT

# GIT_DIR, GIT_WORK_TREE, GIT_INDEX_FILE and the rest of git's repository variables would point the
# git calls below at the caller's repository; a template directory or a global config of the
# caller's could add hooks or settings to the ones they make.
unset $(git rev-parse --local-env-vars) GIT_TEMPLATE_DIR
: >"$TMP/gitconfig"
GIT_CONFIG_NOSYSTEM=1
GIT_CONFIG_GLOBAL=$TMP/gitconfig
export GIT_CONFIG_NOSYSTEM GIT_CONFIG_GLOBAL

# The release layout: the publish tree with models/ beside the executable.
APP=$TMP/app
mkdir -p "$APP"
cp -R "$PUBLISH/." "$APP/"
if [ ! -f "$APP/models/registry.json" ]; then
  cp -R "$REPO/models" "$APP/models"
fi
if [ ! -f "$APP/models/bge-small-en-v1.5/model.onnx" ]; then
  echo "aot-sync-smoke: the embedding model is missing: run sh scripts/fetch-bge-small.sh" >&2
  exit 2
fi
BIN=$APP/$EXE

# `sync doctor` asks gh who is signed in: a stub that is signed out (exit 4) stands first on the PATH, so no real gh is
# asked and nothing uses the network.
mkdir -p "$TMP/bin"
printf '#!/bin/sh\nexit 4\n' >"$TMP/bin/gh"
chmod +x "$TMP/bin/gh"

FAILURES=0
OUT=$TMP/out

fail() {
  FAILURES=$((FAILURES + 1))
  echo "FAIL: $1"
  sed 's/^/    | /' "$OUT"
}

# on <machine> <command...>: run with that machine's environment and nothing of the caller's.
on() {
  machine=$TMP/$1
  shift
  mkdir -p "$machine/home" "$machine/data" "$machine/tmp"
  (
    cd "$machine/home" &&
      env -i \
        PATH="$TMP/bin:$PATH" \
        HOME="$machine/home" \
        TOTAL_RECALL_HOME="$machine/data" \
        TOTAL_RECALL_NO_UPDATE_CHECK=1 \
        TMPDIR="$machine/tmp" \
        GIT_CONFIG_NOSYSTEM=1 \
        GIT_CONFIG_GLOBAL="$machine/home/.gitconfig" \
        GIT_TERMINAL_PROMPT=0 \
        "$@"
  )
}

# check <label> <status>: the last command's output and exit status.
check() {
  if grep -E 'missing native code|Unhandled exception' "$OUT" >/dev/null; then
    fail "$1: an AOT failure in the output (exit $2)"
  elif [ "$2" -ne "$WANT" ]; then
    fail "$1: exit $2, expected $WANT"
  else
    echo "ok: $1"
  fi
}

# run <exit status> <machine> <args...>
run() {
  WANT=$1
  who=$2
  shift 2
  status=0
  on "$who" "$BIN" "$@" >"$OUT" 2>&1 </dev/null || status=$?
  check "$who: $*" "$status"
}

# says <text>: the last command's output holds this fixed text.
says() {
  grep -F -- "$1" "$OUT" >/dev/null || fail "expected output: $1"
}

# mcp <machine> <request>...: one MCP server session over stdio.
mcp() {
  who=$1
  shift
  {
    echo '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"aot-sync-smoke","version":"0"}}}'
    echo '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    n=2
    for call in "$@"; do
      printf '{"jsonrpc":"2.0","id":%d,"method":"tools/call","params":%s}\n' "$n" "$call"
      n=$((n + 1))
    done
  } >"$TMP/requests"
  WANT=0
  status=0
  on "$who" "$BIN" serve >"$OUT" 2>&1 <"$TMP/requests" || status=$?
  check "$who: serve ($# tool calls)" "$status"
  answers=$(grep -c '"result"' "$OUT" || true)
  [ "$answers" -eq $(($# + 1)) ] || fail "$who: serve answered $answers of $(($# + 1)) requests"
  if grep -F '"isError":true' "$OUT" >/dev/null; then
    fail "$who: serve: a tool call failed"
  fi
}

db() { sqlite3 "$TMP/$1/data/total-recall.db" "$2"; }

# id_of <machine> <content>
id_of() {
  db "$1" "SELECT id FROM warm_memories WHERE content = '$2' UNION ALL SELECT id FROM hot_memories WHERE content = '$2' UNION ALL SELECT id FROM cold_memories WHERE content = '$2'"
}

# import <machine> <content>...
import() {
  who=$1
  shift
  {
    printf '{"version":1,"entries":['
    sep=
    for content in "$@"; do
      printf '%s{"content":"%s","tier":"warm","content_type":"memory","type":"memory"}' "$sep" "$content"
      sep=,
    done
    printf ']}'
  } >"$TMP/import.json"
  run 0 "$who" memory import "$TMP/import.json"
}

configure() {
  mkdir -p "$TMP/$1/data"
  printf '%s\n' "$2" >"$TMP/$1/data/config.toml"
}

REMOTE=$TMP/remote.git
git init --quiet --bare --initial-branch=main "$REMOTE" 2>/dev/null || git init --quiet --bare "$REMOTE"

echo "--- invalid git_sync values are reported, not fatal"
configure bad '[git_sync]
remote = 5
branch = 9
interval_seconds = "often"
session_start = 3
session_start_soft_seconds = 4000
session_end = "yes"
session_end_seconds = 99999
delete_guard_percent = 500'
run 0 bad sync status
says "configured remote: not set"
says "host check:"
mcp bad '{"name":"status","arguments":{}}'
configure bad '[git_sync]
interval_seconds = 99999
session_start = "never"
session_start_soft_seconds = 30
session_start_max_seconds = 20
session_start_stall_seconds = "x"'
run 0 bad sync status

echo "--- refusals"
configure other '[storage]
mode = "cortex"'
run 1 other sync init --url "$REMOTE"
says "storage mode is 'cortex'"
run 2 other config set git_sync.remote "$REMOTE"
says "refusing to set 'git_sync.remote'"
run 1 other config set __proto__.x 1
says "Invalid config key segment"
configure unjoined '[storage]
mode = "git"'
run 5 unjoined sync now
says "refused: not-joined: "
run 5 unjoined sync now --json
says '"status":"not-joined"'

echo "--- init on a, join on b"
# Below the minimum, so the warning for a number is built on every command. "warn" keeps the MCP
# server from starting a background re-index of the seeded vectors in these short sessions.
quiet='[embedding]
on_model_change = "warn"
[git_sync]
interval_seconds = 5'
configure a "$quiet"
configure b "$quiet"
import a alpha-one alpha-two alpha-three filler-01 filler-02 filler-03 filler-04 filler-05 \
  filler-06 filler-07 filler-08 filler-09 filler-10 filler-11 filler-12
run 0 a memory pin "$(id_of a alpha-two)"
# init and join run the first sync themselves, so this covers it under AOT too.
run 0 a sync init --url "$REMOTE"
says "pushed "
says "this machine: 15 new"
run 0 a sync status
says "last sync: "
says "(just now)"
says "conflicts: 0"
# The Claude Code panel runs this on every machine; here it reads counts, pins and the sync state.
run 0 a panel status --json
says '"storage":"git"'
says '"pins":{"count":1,'
says '"sync":{'
run 0 a panel sync --json
says '"state":"joined"'
run 0 b sync join "$REMOTE"
says "pulled: "
says "waiting for you: 1 pins"
run 0 b sync status
says "pins awaiting review: 1"
# The --json objects come from source-generated serialisers, which only this binary exercises under AOT.
run 0 b sync status --json
says '"joinState":"joined"'
run 0 b sync doctor --json
says '"status":"ok"'
says '"command":"doctor"'
says '"signedIn":false'
run 0 b sync review list --json
says '"kind":"new-pin"'
run 0 b sync review list
says "new-pin"
run 0 b sync review show "$(id_of b alpha-two)"

echo "--- changes, a held-back entry and a conflict"
run 0 b memory pin "$(id_of b alpha-three)"
run 0 b sync now
run 0 a sync now
import a beta-new "token ghp_0123456789abcdefghijklmnopqrstuvwxyz"
mcp a \
  "{\"name\":\"memory_update\",\"arguments\":{\"id\":\"$(id_of a alpha-one)\",\"content\":\"alpha-one edited on a\"}}" \
  "{\"name\":\"memory_delete\",\"arguments\":{\"id\":\"$(id_of a alpha-three)\"}}"
says "git_sync.interval_seconds: 5 is below the minimum of 30; using 30"
mcp b "{\"name\":\"memory_update\",\"arguments\":{\"id\":\"$(id_of b alpha-one)\",\"content\":\"alpha-one edited on b\"}}"
run 0 a sync now
says "held back from the push: 1 newly blocked"
says "removed"
says "changed"
run 0 a sync status
says "blocked: 1"
# b pinned the memory a deleted: the deletion waits for an answer (exit 3).
run 3 b sync now
says "1 deletions held for your answer"
says "note: deletions-held:"
run 0 b sync status
says "held deletions: 1 waiting for you"
says "conflicts: 1"
run 0 b sync review list
says "held-delete"
says "conflict"
run 0 b sync review accept "$(id_of b alpha-three)"
run 0 b sync now
run 0 a sync unblock "$(id_of a 'token ghp_0123456789abcdefghijklmnopqrstuvwxyz')"
run 0 a sync now

echo "--- the delete guard"
set --
ids=
for n in 01 02 03 04 05 06 07 08 09 10 11 12; do
  id=$(id_of a "filler-$n")
  ids="$ids $id"
  set -- "$@" "{\"name\":\"memory_delete\",\"arguments\":{\"id\":\"$id\"}}"
done
mcp a "$@"
run 3 a sync now
says "(the delete guard stopped them)"
run 0 a sync review list
says "held-delete"
for id in $ids; do
  run 0 a sync review accept "$id"
done
run 0 a sync status
says "(12 accepted, carried out by the next sync)"
run 0 a sync now
says "removed"

echo "--- a damaged clone"
head=$(find "$TMP/b/data" -type f -path '*/repo/.git/HEAD')
if [ -n "$head" ]; then
  echo garbage >"$head"
else
  fail "b has no clone to damage"
fi
# A new copy cannot prove the repository's history, so what a deleted is held here (exit 3).
run 3 b sync now
says "moved aside to"
says "12 deletions held for your answer"
says "history could not be proven"
for id in $ids; do
  run 0 b sync review accept "$id"
done
run 0 b sync status
says "damaged clones kept: 1 (newest: "

echo "--- the age of the last sync"
db b "UPDATE _meta SET value = '2020-01-01T00:00:00.000Z' WHERE key = 'git_sync_last_ok'" >"$OUT" 2>&1 ||
  fail "could not age the last sync of b"
run 0 b sync status
says "days ago)"

echo "--- an unreachable remote"
mv "$REMOTE" "$REMOTE.away"
run 1 b sync now
says "refused: unreachable: fetch RemoteNotFound: "
run 0 b sync status
says "last error: 2"
says " fetch RemoteNotFound: "
# without a local copy the same outage fails in the clone step
rm -rf "$TMP/b/data/sync"
run 1 b sync now
says "refused: unreachable: clone RemoteNotFound: "
mv "$REMOTE.away" "$REMOTE"
run 0 b sync now

echo "--- a push the remote rejects"
printf '#!/bin/sh\nexit 1\n' >"$REMOTE/hooks/pre-receive"
chmod +x "$REMOTE/hooks/pre-receive"
import a gamma-rejected
run 1 a sync now
says "refused: failed: push Other: "
rm "$REMOTE/hooks/pre-receive"
run 0 a sync now
says "pushed "

echo "--- source files through the MCP server"
printf 'export class Smoke {}\nexport function smoke() { return 1 }\n' >"$TMP/smoke.ts"
printf 'const x = require("y")\nclass Other {}\n' >"$TMP/smoke.js"
mcp a \
  '{"name":"session_start","arguments":{}}' \
  "{\"name\":\"kb_ingest_file\",\"arguments\":{\"path\":\"$TMP/smoke.ts\"}}" \
  "{\"name\":\"kb_ingest_file\",\"arguments\":{\"path\":\"$TMP/smoke.js\"}}" \
  '{"name":"status","arguments":{}}'

echo "--- a repository written by a newer total-recall"
git init --quiet "$TMP/edit"
(
  cd "$TMP/edit" &&
    git pull --quiet "$REMOTE" main &&
    sed 's|total-recall/v1|total-recall/v2|' manifest.json >manifest.new &&
    mv manifest.new manifest.json &&
    git -c user.name=smoke -c user.email=smoke@example.invalid commit --quiet -am "newer format" &&
    git push --quiet "$REMOTE" HEAD:main
) >"$OUT" 2>&1 || fail "could not write a newer format to the remote"
run 4 b sync now
says "the repository uses a newer format (version 2): update total-recall"
run 0 b sync status
says "repository format: newer than this build"

echo "--- leave"
run 0 b sync leave

if [ "$FAILURES" -ne 0 ]; then
  echo "aot-sync-smoke: $FAILURES failure(s)" >&2
  exit 1
fi
echo "aot-sync-smoke: OK"
