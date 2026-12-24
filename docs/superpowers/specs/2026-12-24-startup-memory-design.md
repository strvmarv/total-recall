# Memory is in context when a session starts, whatever the model does

> **Draft.** What stands under Goal, Non-goals, Shared decisions and Breakdown is agreed. The open points are settled one at a time and moved up; that section and this note go before the review.

## Goal

A session starts with the person's pinned directives and hot memories in the model's context, without the model having to do anything.

Why: today they arrive only in the result of the `session_start` tool, so only when the model follows the instruction to call it. Models skip it: in the evaluation Haiku 5.5 never called it on its own (0 of 20 runs), and Sonnet 5.6 skipped it in 2 of 20, the 2 runs in which it missed a pinned rule.

This is a first, small step to find out whether the direction is worth following. Claude Code with SQLite storage comes first. The design lets another host or another database be added without reworking what is already there.

Success: to be set with the evaluation (open point 3).

## Non-goals

- Shipping this for hosts other than Claude Code, or for Postgres. They keep their current behaviour.
- Running the upkeep of `session_start` (imports, sync, warm sweep) without the model. The model is still asked to call `session_start` for it, and when it doesn't, the upkeep is skipped, as today. An observation for a follow-up: the MCP server has an unused callback for when a client connects, and the upkeep could run from there.
- Rewriting the rendering code in F#.
- One shared function for gathering and rendering the startup memory. `session_start`, `session_refresh` and the new command each keep their own copy of those steps; merging them is a later refactoring.

## Shared decisions

- **A hook puts the memory in, not the model.** A host's session-start hook runs a total-recall command that reads the store itself and prints the memory. It needs neither the MCP server nor a tool call.
- **The hook only reads.** It opens the database with the existing `ReadOnlyDatabase`, so it cannot migrate, import, count an injection or change anything else.
- **An ordinary CLI command.** What the hook runs is an `ICliCommand` in `TotalRecall.Cli`, registered and dispatched like every other command, with no special case in `TotalRecall.Host`.
- **The host's name decides the rest.** The hook passes only `--host <id>`, as `pinned-floor` does. The command looks up that host's size limit and output format in one place, so a new host is a new entry there plus its hook. Nothing else in the command knows a host.
- **One rendering, below every entry point.** The memory is rendered by the code `session_start` uses: `PinnedBlockRenderer` for the pins and `HotContextBuilder` for the hot tier, both in `src/TotalRecall.Infrastructure/Memory/`, because `TotalRecall.Server` and `TotalRecall.Cli` don't reference each other. It is pure: entries and options in, text out, with no store, configuration, clock or host.
  - By the rule "pure functions live in Core" its ideal home is `TotalRecall.Core`. Core is F#, so moving it there is a rewrite of about 490 lines that could change the text the model sees. `Infrastructure/Memory` already holds shared pure C# helpers, among them the two this code works with (`PinnedBlockRenderer`, `AutoTagger`). A later port would take all three together.
- **Nothing that must be followed goes missing silently.** A pinned directive is sent whole or not at all, and when one is left out both the model and the person are told.
- **A failure to load memory is always reported.** It should never happen, so it is treated as a fault: every time the memory can't be loaded, whatever the cause and also on a first run, the person is told that it wasn't loaded and why, and the model is told to call `session_start`. The session itself is never blocked. An empty store, or no database yet, is not a failure: there is nothing to load and nothing is said.

## Open points

Each gives the current proposal, not a decision.

1. **Resumed sessions.** The hook adds no memory on resume, because the restored conversation should still hold it. Not tested yet.
2. **Adding a database.** Which piece is storage-specific, and what a new one must supply.
3. **Proof.** What the evaluation measures and the numbers that count as success.

## Breakdown

### Part 1: Claude Code starts with pins and hot memories in context
Scope: the `startup-context` command and the `SessionStart` hook that runs it in Claude Code. It prints the pins that apply to the project, then the hot memories, within the 10,000 characters Claude Code keeps of a hook's context. As many whole pins as fit are sent, and hot memories take the room left. When pins are left out, a notice above the pins tells the model how many are missing and to call `session_start` for them, and a `systemMessage` tells the person how many of their pins were loaded and that shortening or unpinning some loads them all. Hot memories left out are not reported, as today. First, the hot-tier rendering moves from the server to `HotContextBuilder` in a pull request of its own, with the same output before and after. Includes the user documentation. The hook script reports a failure itself when the command can't (no engine yet, a crash, output it can't use), and it gives up before Claude Code's own timeout, which would discard the message. What happens on resume is not settled yet. Leaves the second copy that `session_start` returns to Part 2.
Depends on: none
Done when: a new Claude Code session has the project's pins and hot memories in context before its first turn without a tool call, and with more pins than fit no pin arrives cut, and the model and the person are each told how many are missing. With the engine missing, the database locked or not yet migrated, or the command hanging, the session starts and both are told that memory was not loaded.

### Part 2: session_start leaves out memory the hook already loaded
Scope: an optional argument of `session_start`, `skip_memory`, false by default. With it the result holds no pins and no hot memories, and is otherwise unchanged: upkeep, hints, tier counts and the skills list. When the hook has loaded everything, its text asks the model to call `session_start` with `skip_memory: true`. When pins were left out or loading failed, it asks for a call without the argument, which returns everything. The server trusts the argument: it checks no token and keeps no record of what the hook sent. So a call without it repeats the memory, and memories that the call's own upkeep brings in are seen in the next session.
Depends on: Part 1
Done when: in a session whose hook loaded everything, a model that follows the hook's text has each pin and hot memory in context once and still gets the hints, and a call without the argument returns what it returns today.
