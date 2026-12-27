# session_start answers quickly and loads the rest in the background

## Goal

`session_start` answers within seconds however much there is to import, on a first run above all. The slow work runs
behind it, the other tools stay usable meanwhile, and the person can see what is still loading.

Why now: on 2026-12-27 a first `session_start` in this repository took about 21 minutes to
import 172 docs files, and every other tool call, `status` included, waited behind it. `docs/TODO.md` records
about 87 s on a fresh store with a large history from other tools, past Cursor's fixed 60 s request limit.

## Non-goals

- Handling MCP requests in parallel. The handlers share one SQLite connection.
- Making an import itself faster, or skipping docs by size.
- Removing project-docs collections that are already there twice.
- Work on the path that is already bounded: the vector repair (5 s), the sweeps, and the skill listing (its HTTP
  time limit). The one-time tier v2 move also stays where it is.
- An explicit import (`import_host`, `kb_ingest_*`, `kb_refresh`, the CLI) staying synchronous is intended.
- A lock between servers in `postgres` mode (see The docs lock).

## Anti-goals

- A background job that makes the machine or the other tools noticeably slow.
- Silence: an answer that looks complete while an import is still running or has failed.

## Approaches

1. **One background loader inside the server (chosen).** The re-index already works this way: its own connection, live
   progress, a clean stop. It needs care at shutdown and a thread limit.
2. A time limit on the current code, continuing at the next `session_start`. The smallest change, but this repository
   would need hundreds of starts, and one large file overruns the limit because a file cannot be interrupted.
3. A detached import process. It finishes after the session closes, but holds a second model in memory after the person
   quit and needs process handling on every platform.

The person also chose what may be waited for: memories, briefly. Docs never.

## The loader

One per server process. Initializing the session starts it, once, whichever tool does that (`session_start`, or
`session_refresh` when it is called first); nothing starts it at boot, so `initialize`, `tools/list` and `dump-catalog`
stay as they are. It runs four steps in this order, and a step that fails is logged and does not stop the next:

1. **Memories:** `ImportMemories` of every importer that detects its tool. Some of these write knowledge (Claude Code's
   `reference` files), outside the docs lock, so those get an id derived from the content and are completed on retry, as
   imported memories already are: two servers cannot store one twice.
2. **Usage:** the usage scan. After the memories, because its first pass reads every transcript and can take long.
3. **Knowledge:** `ImportKnowledge` of every such importer, project docs last, under the docs lock.
4. **Self-test:** the version-gated smoke test, with today's skip rules and 20 s cap.

It has its own database connection and its own stores, importers and logs over it, because the server's connection is
not safe to share between threads. In `cortex` mode its store queues for Cortex as the importers do today. In
`postgres` mode it uses the shared data source, which is a thread-safe pool.

It has its own embedder, limited to 2 threads when it is the local model (the archive pass's limit), created only when
there is something to embed and disposed when the loader ends. While it runs, a second copy of the model is in memory.
The import takes longer in total than it would with every core; that is the accepted price of a usable machine.

The usage refresh timer does not run a pass while the loader's usage scan runs.

## What session_start waits for

It starts the loader and waits until steps 1 and 2 are done, or 3 seconds have passed, whichever is first. The time
counts from the loader's start and includes loading the model. Then it goes on as today: sweeps, context, tier counts,
hints. A later call in the same process does not wait again.

If the memories were not done in time, they appear in searches as they are stored. They go to the warm tier, so the
injected context, which is pinned and hot entries, loses little. If the usage scan was not, `lastSessionAge` uses the
usage rows there are.

`session_start` also stops flushing to Cortex itself. The periodic sync, started by the same call, already pulls and
flushes at once. When the loader ends it flushes too, repeating while rows are due. Rows that failed and wait for their
retry time are not due, so one that can never be sent does not keep it going. It also stops after a flush that sent
nothing or could not reach Cortex, which a flush must therefore report, and when the server closes. It does so over its
own connection. The periodic, `session_end` and loader flushes share one in-process
gate, so the same queue is never sent twice at a time; `session_end` does not wait for a flush under way.

## What is reported

`backgroundTasks` gains `loading`, left out when there is nothing to say:

| Field | Meaning |
|---|---|
| `state` | `running`, `waiting` (another server holds the docs lock), `failed`, or, in `status` only, `completed` |
| `step` | `memories`, `usage`, `knowledge` or `selfTest` |
| `done`, `total` | project-docs files looked at and found, once known; else null |
| `errors` | how many files or steps failed |

- `failed` means the loader ended and a step threw or a file could not be imported. Texts go to stderr, not here.
- `session_start` and `status` both read it live, also when `session_start` answers from its cached result.
- While the state is `running` or `waiting`, `session_start` adds a hint, exempt from the five-hint cap as the re-index
  hint is: what is loading, that searches may miss it for now, and that the server is usable.
- `importSummary` holds a row for each importer whose part of step 1 finished before the answer. Its knowledge count and
  the `projectDocs` field cover only what finished by then, so on most calls `projectDocs` is null. No field is removed.

**The self-test result.** It is no longer known when `session_start` answers, and the version is recorded once a run
completes, so a failure would otherwise never be seen. The loader therefore keeps a failing result in `_meta`, beside the
version record and with the same per-machine key in `postgres`. The next `session_start` that finds one
returns it as `smokeTest` and removes it, in this process or a later one and also when the rest of the answer is the
cached result, so it is reported once. It is kept with the version it is about and dropped unread when another version
runs. A run that could not complete is tried again
at each start and so reported again while it keeps failing. A pass is not reported. The panel reads `smokeTest` as
before, so its self-test line appears one `session_start` later.

## The docs lock

Only one server imports knowledge into a database at a time. This prevents today's result, where two servers each made
a `total-recall-project-docs` collection and imported the same files into both. `import_log` did not stop it: it is
checked before the slow embedding, so both servers find the file missing.

- The lock is a row in `_meta`, taken in one atomic statement or transaction. The re-index lock's read-then-write is not
  enough: two servers starting together is the usual case.
- It names the machine, the process, the time it was last renewed and a random token of its holder. Ownership is decided
  by the token, so `import_host` in the same process is not taken for the loader. It is renewed while held, also during one long
  file, and may be taken over when its process is dead on this machine or it was not renewed for 10 minutes. A server
  that finds it has lost the lock stores nothing more and goes back to waiting; the check inside each file's transaction
  makes this safe when a machine wakes from sleep with a stale lock.
- A server that finds it held reports `waiting` and tries again every 30 seconds while it lives. When it gets the lock
  it imports what `import_log` does not have yet, so a second repository's docs are not skipped.
- The existing collection is looked up while the lock is held.
- `kb_remove`, `kb_refresh` and the CLI's forms of them can now run while docs are being imported. They list a
  collection's members once and delete the collection row last, so a file stored in between would be left without a
  collection. They therefore end with one transaction, begun with the write lock, that lists the members again, deletes
  what is left and deletes the collection row; where the command queues
  deletes today (the server tools in `cortex` mode; the CLI forms queue none), the transaction also writes those rows. Members are
  deleted only where the command deletes them today, so the CLI's `kb remove` without its cascade option still removes
  one row. When the collection is gone at a file's
  transaction, this process stops importing project docs and does not create the collection again; the next session
  does what it does today after such a removal. That is an end, not a failure, and is logged.
- `import_host` and `total-recall import-host` take the same lock for knowledge. When it is held they import memories,
  skip knowledge and say so.
- An older version running beside this one does not know the lock. `postgres` has none: its database is shared by
  machines, and the race there stays as it is today.

## Stopping

Closing the server cancels the loader. It notices between two embeddings, and the shutdown waits for it with the other
background work before the native libraries are torn down (the rule in `AGENTS.md`, Shutdown and background work).
A cancelled import is not an error and is not counted as one.

Being killed is as normal as being closed: the npm shim ends the engine with a plain kill, which runs no cleanup. So
what is stored must be right at any moment.

- Everything is embedded first. Then one transaction, begun with the write lock, stores the file: its rows, their
  vectors, its `import_log` row and, in `cortex` mode, its sync queue rows, which are in the same database. This holds
  for every file or entry the loader imports, by whichever importer.
- In step 3 the same transaction first checks that this server still holds the docs lock and that `import_log` does not
  have the content yet and, for a project-docs file, that the collection still exists. If one fails, nothing is stored;
  content already imported is skipped, and the other two are under The docs lock.
- The project-docs collection is created with its vector in one transaction, which checks the lock too.
- The ingest check, which embeds again, runs after the commit and cannot undo it.

A file that was cut off leaves nothing and is imported from the start next time; files already done are not repeated. In
`postgres` mode a kill between two writes can still leave part of a file, as today.

## Tests

With fake importers and embedders, and no real waiting:

- an importer that never returns: `session_start` answers after the wait, `status` and `memory_search` answer after it;
- step 1 finishing inside the wait: its memories are in the counts of that answer, also when the usage scan never ends;
- order of steps, a failing step, `loading` in each state, live on a cached `session_start`;
- two loaders on one database started together: one collection, every file once; takeover from a dead holder and from a
  stale one, also while the old holder is in the middle of a file; the waiting one then imports its own repository's files;
- the collection removed between two files, and a file stored while the removal is under way: no entry is left without a
  collection, and it is not created again;
- a kill or a lost lock during a knowledge file of another importer than project docs: stored once in the end;
- cancel in the middle of a file: nothing of it stored, no error counted, `Dispose` returns after the loader stopped;
- a failure between any two writes of a file, the queue rows included, standing in for a kill: nothing of it stored, and the next run stores
  it once; a cancel during the ingest check: the file stays and is not imported again;
- two servers importing the same `reference` file at once: one entry;
- a failing self-test is reported by the next `session_start`, once, in the same process too, and not after an update;
- a Cortex server that does not answer does not delay `session_start`; the loader's flush sends a queue longer than
  one batch, and ends when a row cannot be sent.

Existing tests that expect imports to be complete when `session_start` returns wait for the loader instead.

By hand: a first run in this repository with a published binary and an empty data directory; the time of
`session_start` and of a `status` right after it goes in the pull request.

## Documentation

`AGENTS.md` (Session Lifecycle, Shutdown and background work, WHERE TO LOOK), the two skill files that describe the
startup announcement and the Kiro steering file (say what `loading` means), and the Cursor item in `docs/TODO.md`.

## Left to the builder

Class names and files, how cancellation reaches the importers, whether the lock shares code with the transcript
archive's lease, and how tests replace the clock and the wait.
