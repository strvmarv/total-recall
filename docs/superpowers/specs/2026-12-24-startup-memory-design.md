# Memory is in context when a session starts, whatever the model does

## Goal

A session starts with the person's pinned directives and hot memories in the model's context, without the model having to do anything.

Why: today they arrive only in the result of the `session_start` tool, so only when the model follows the instruction to call it. Models skip it: in the evaluation Haiku 5.5 never called it on its own (0 of 20 runs), and Sonnet 5.6 skipped it in 2 of 20, the 2 runs in which it missed a pinned rule.

This is a first, small step to find out whether the direction is worth following. Claude Code comes first, with SQLite and then Postgres storage. The design lets another host or another database be added without reworking what is already there.

Success, measured by the evaluation in Part 4 with Haiku 5.5 and Sonnet 5.6, 10 runs of every scenario per model:

- A pinned rule that the task never mentions is followed in at least 9 of 10 runs, in a new session and after `/clear`, a compaction, a resume and a fork.
- Every pin and hot memory that fits is in context before the first turn in every run, and none is there twice when the model follows the hook's text.
- When the model calls `session_start`, a session uses at most 10% more input tokens than today.

How often a model acts on a notice (pins left out, memory not loaded) is measured and reported without a pass mark, because it depends on the model again. In the earlier evaluation Haiku never called `session_start` on the hook's request (0 of 20), so the message to the person is what can be relied on there.

## Non-goals

- Shipping this for hosts other than Claude Code. They keep their current behaviour.
- Running the upkeep of `session_start` (imports, sync, warm sweep) without the model. It still depends on the model calling `session_start`, and when the model doesn't, the upkeep is skipped, as today. For now the hook's text makes the call a firm instruction (Part 2). Known improvement, which would make the upkeep reliable: the MCP server has an unused callback for when a client connects, and the upkeep could run from there. The instruction can then be softened or removed.
- Rewriting the rendering code in F#.
- Loading as many hot memories as `session_start` does. The hook has 10,000 characters for everything, `session_start` a larger budget, so with a large hot tier fewer hot memories are in context than after a full `session_start` call today. The rest can still be found by searching. Known improvement: say how many were left out, as for pins. The evaluation includes such a store, to see what it costs.
- Loading memory into a resumed or forked conversation that never got it, because it began before this feature or because loading failed then.
- Moving the server's opening of the store into `TotalRecall.Infrastructure`, where it belongs. A comment on the new class says so, so that the two can be merged later.
- One shared function for gathering and rendering the startup memory. `session_start`, `session_refresh` and the new command each keep their own copy of those steps; merging them is a later refactoring.

## Shared decisions

- **A hook puts the memory in, not the model.** A host's session-start hook runs a total-recall command that reads the store itself and prints the memory. It needs neither the MCP server nor a tool call.
- **A hook entry of its own.** The existing `SessionStart` hook already fills most of its 10,000 characters with instructions, and Claude Code counts each hook separately.
- **The hook only reads.** It never migrates, imports, counts an injection or changes anything else.
- **The database is chosen by the code the server uses.** `SyncSetup.effectiveMode` in `TotalRecall.Core` decides the storage mode for the server, git sync and the panel already, and the command calls it too. Only opening the store is new: a small class in `TotalRecall.Infrastructure` that returns an `IStore` for the mode, and everything after it uses only `IStore`. The server's own opening code can't be reused, because it also migrates, starts the embedder and builds the importers. The modes `local`, `git` and `cortex` all keep their memories in the SQLite file, which is opened with the existing `ReadOnlyDatabase`. Any other value opens SQLite, as in the server. A new database is an `IStore` implementation plus an entry there.
- **An ordinary CLI command.** What the hook runs is an `ICliCommand` in `TotalRecall.Cli`, registered and dispatched like every other command, with no special case in `TotalRecall.Host`.
- **The host's name decides the rest.** The hook passes only `--host <id>`, as `pinned-floor` does. The command looks up that host's size limit and output format in one place, so a new host is a new entry there plus its hook. Nothing else in the command knows a host.
- **One rendering, below every entry point.** The memory is rendered by the code `session_start` uses: `PinnedBlockRenderer` for the pins and `HotContextBuilder` for the hot tier, both in `src/TotalRecall.Infrastructure/Memory/` (the hot tier's code moves there in a pull request before Part 1, with the same output), because `TotalRecall.Server` and `TotalRecall.Cli` don't reference each other. It is pure: entries and options in, text out, with no store, configuration, clock or host.
  - By the rule "pure functions live in Core" its ideal home is `TotalRecall.Core`. Core is F#, so moving it there is a rewrite of about 490 lines that could change the text the model sees. `Infrastructure/Memory` already holds shared pure C# helpers, among them the two this code works with (`PinnedBlockRenderer`, `AutoTagger`). A later port would take all three together.
- **Nothing that must be followed goes missing silently.** A pinned directive is sent whole or not at all, and when one is left out both the model and the person are told.
- **A failure to load memory is always reported.** It should never happen, so it is treated as a fault: every time the memory can't be loaded, whatever the cause and also on a first run, the person is told that it wasn't loaded and why, and the model is told which tool to call instead. The reason is one of a set of fixed texts, never an error message passed on, because such a message can hold a connection string. The session itself is never blocked. An empty store, or no database yet, is not a failure: there is nothing to load and nothing is said. The server starts at the same moment and may be creating or migrating the database, so the command retries within its time limit before it reports.

## Breakdown

### Part 1: Claude Code starts with pins and hot memories in context
Scope: the `startup-context` command and the Claude Code `SessionStart` hook that runs it, with SQLite. It prints the project's pins, then the hot memories, within the 10,000 characters Claude Code keeps. As many whole pins as fit are sent. When some are left out, a notice above the pins tells the model how many and which tool returns them all, and a `systemMessage` tells the person how many were loaded and that shortening or unpinning some loads them all. Hot memories left out are not reported for now (known improvement, see Non-goals). The hook adds memory on `startup`, `clear` and `compact`, not on `resume` or `fork`, where the conversation still holds it. The tool named is `session_start`, but `session_refresh` after `clear` and `compact`: the server keeps running and `session_start` would repeat its first result. A store with pins still in the old `pinned_*` tables counts as not migrated. The hook script reports a failure itself when the command can't, and gives up before Claude Code's timeout. Includes user docs. A second copy from `session_start` is left to Part 2.
Depends on: none
Done when: a session has its pins and hot memories in context before the first turn, also after `/clear` and a compaction. With more pins than fit none arrives cut, model and person are told how many are missing, and the named tool returns them. With the engine missing, the database locked or not migrated, or the command hanging, the session starts and both are told.

### Part 2: session_start leaves out memory the hook already loaded
Scope: an optional argument of `session_start`, `skip_memory`, false by default. With it the result holds no pins and no hot memories, and is otherwise unchanged: upkeep, injection counts, hints, tier counts and the skills list. Until the upkeep runs without the model (Non-goals), every text of the hook that names a tool is a firm instruction with its reason: call it before anything else, because it runs maintenance that nothing else does. When all pins were loaded, the instruction is `session_start` with `skip_memory: true`, whatever the start was and also when some hot memories didn't fit. On resume and fork the hook adds only the instruction, to pass `skip_memory: true` if the memory block is in the conversation with no pins left out, and to call without it otherwise. When pins were left out or loading failed, it names the tool of Part 1, without the argument. The skill text that the existing hook sends, and the `using-total-recall` skill, order a plain `session_start` call. Both keep that order and gain one sentence: when a total-recall startup message says how to call it, do that. So where the new hook is silent (an empty store, no database, Postgres before Part 3, other hosts), the call stays plain. The server trusts the argument: it checks no token and keeps no record of what the hook sent. So a call without it repeats the memory, and memories that the call's own upkeep brings in are seen in the next session.
Depends on: Part 1
Done when: in a session whose hook loaded all pins, also after `/clear`, a compaction or a resume, a model that follows the hooks' text has no pin or hot memory in context twice and still gets the hints. Where the new hook says nothing, the model is asked for a plain call as today, and that call returns what it returns today.

### Part 3: The same with Postgres storage
Scope: the Postgres entry in the class that opens the store. It uses the existing `PostgresStore` without running migrations, and limits the time to connect so that the hook can still report an unreachable server. Pins, hot memories, notices and the hook are those of Part 1. A connection string that can't be read is a failure with a fixed text, as in the server. The hook does not fall back to the local store as the server does: it reports the failure. Until this part ships, the hook adds nothing in Postgres mode, as today. The Postgres tests need a database and are skipped in CI, so they are run by hand and the result is given in the pull request.
Depends on: Part 1
Done when: with Postgres storage a session starts with the same memory text as a SQLite store holding the same entries, and with the server unreachable or not migrated the session starts and the model and the person are told that memory was not loaded.

### Part 4: An evaluation shows whether the direction is worth following
Scope: a harness, run by hand, that starts real Claude Code sessions on a seeded store holding nothing from the machine it runs on. Compared with a build without the hook: a pinned rule for a commit message, a pinned rule of another kind, recalling a pin and a hot memory, and a session told to follow its startup instructions. Only with the hook: the pinned rule after `/clear`, after a compaction, after a resume and in a fork, more pins than fit, more hot memories than fit, and memory that can't be loaded. It records whether the rule was followed, how often each memory reached the model, whether `skip_memory` was passed, whether the model acted on a notice, input tokens and cost. It starts from the harness of the earlier attempt (pull request #5 in the fork), which tested one pinned rule, one short store and only new sessions. What a model has no part in, such as the message to the person or an empty store, is covered by ordinary tests.
Depends on: Part 2
Done when: the numbers under Success are measured with 10 runs per scenario and model, and published with a recommendation to go on, change or stop.
