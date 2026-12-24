# Memory is in context when a session starts, whatever the model does

> **Draft.** Only what stands under Goal, Non-goals and Shared decisions is agreed. The open points are settled one at a time and moved up; that section and this note go before the review.

## Goal

A session starts with the person's pinned directives and hot memories in the model's context, without the model having to do anything.

Why: today they arrive only in the result of the `session_start` tool, so only when the model follows the instruction to call it. Models skip it: in the evaluation Haiku 5.5 never called it on its own (0 of 20 runs), and Sonnet 5.6 skipped it in 2 of 20, the 2 runs in which it missed a pinned rule.

Claude Code with SQLite storage comes first. The design lets another host or another database be added without reworking what is already there.

Success: to be set with the evaluation (open point 7).

## Non-goals

- Shipping this for hosts other than Claude Code, or for Postgres. They keep their current behaviour.
- Rewriting the rendering code in F#.

## Shared decisions

- **One rendering, below every entry point.** The startup memory is rendered by the code `session_start` uses: `PinnedBlockRenderer` for the pins and `HotContextBuilder` for the hot tier, both in `src/TotalRecall.Infrastructure/Memory/`. `TotalRecall.Server` and `TotalRecall.Cli` don't reference each other, so what both need lives in a layer below them.
  - The rendering is pure: entries and options in, text out. It reads no store, configuration or clock, and knows no host. Reading the store, a host's size limit and a host's output format belong to the caller.
  - By the rule "pure functions live in Core" its ideal home is `TotalRecall.Core`. It stays out because Core is F#, so moving about 490 lines there is a rewrite that could change the text the model sees. `Infrastructure/Memory` already holds shared pure C# helpers, among them the two this code works with (`PinnedBlockRenderer`, `AutoTagger`). A later port to Core would take all three together.
  - The hot-tier rendering leaves the server as a pure move, in a pull request of its own, with the same output before and after.
- **The command is an ordinary CLI command.** What a hook runs is an `ICliCommand` in `TotalRecall.Cli`, registered and dispatched like every other command, with no special case in `TotalRecall.Host`.

## Open points

Each gives the current proposal, not a decision.

1. **How the memory gets in.** A `SessionStart` command hook runs the CLI command, which reads the store read-only and prints the pins and hot tier within the host's limit (Claude Code keeps at most 10,000 characters of hook context).
2. **When the memory can't be read.** The hook says so and asks the model to call `session_start`, instead of printing nothing.
3. **Duplicates.** No delivery token or record. A model that calls `session_start` anyway gets the same memories a second time.
4. **Upkeep** (imports, sync, warm sweep). The server runs it when the client connects, not when the model calls `session_start`. Memories it brings in may show up only in the next session, and the hints `session_start` returns need another way to the model.
5. **Resumed sessions.** The hook adds no memory on resume, because the restored conversation should still hold it. Not tested yet.
6. **Adding a host or a database.** Which piece is host-specific, which is storage-specific, and what each new one must supply.
7. **Proof.** What the evaluation measures and the numbers that count as success.

## Breakdown

Written once the open points are settled.
