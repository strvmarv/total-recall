# MCP tools

The MCP server exposes 45 core tools in every backend mode; local SQLite and Cortex modes add usage, cache, skill, feedback, and archive tools (56 in SQLite mode and 57 in Cortex mode). Most tool names follow the pattern `<domain>_<action>` (`status` and `insights`, for example, do not).

| Category | Tools |
|---|---|
| Session | `session_start`, `session_end`, `session_context`, `session_refresh` |
| Memory | `memory_store`, `memory_get`, `memory_get_all`, `memory_update`, `memory_delete`, `memory_inspect`, `memory_search`, `memory_list`, `memory_recent`, `memory_extract`, `memory_feedback`† |
| Tier management | `memory_promote`, `memory_demote`, `memory_pin`, `memory_unpin`, `memory_history`, `memory_lineage` |
| Import / Export | `memory_export`, `memory_import`, `import_host` |
| Knowledge base | `kb_ingest_file`, `kb_ingest_dir`, `kb_search`, `kb_list_collections`, `kb_refresh`, `kb_remove`, `kb_summarize`, `kb_resolve` |
| Compaction | `compact_now` |
| Eval | `eval_report`, `eval_benchmark`, `eval_compare`, `eval_snapshot`, `eval_grow` |
| Config | `config_get`, `config_set` |
| Insights | `insights` |
| Tasks | `task_create`, `task_update`, `task_list` |
| Status & Usage | `status`, `usage_status`† |
| Cache | `cache_check`†, `cache_store`† |
| Migration | `migrate_to_remote` |
| Transcript archive† | `transcript_search`, `transcript_get`, `transcript_sessions` |
| Skills† | `skill_search`, `skill_get`, `skill_list`, `skill_import_host`, `skill_delete` *(skill_delete: Cortex mode only)* |

†Unavailable in Postgres mode (local SQLite + Cortex modes only).

Sticky (pinned) surface: `memory_pin` sets the sticky flag on an entry, moving it into the hot tier (with optional `scope: "project" | "global"`); `memory_unpin` clears the flag, leaving the entry in hot as an earned resident; `memory_store` accepts `pinned: true` to store-and-pin new content directly as sticky-hot; `memory_promote` / `memory_demote` reject a sticky entry as source or target (unpin it first). `memory_list` accepts a `sticky: true` filter, and `status` reports a sticky count (surfaced as `tierSummary.pinned` for wire compatibility). **Project-scoped injection** (enabled by `tiers.pinned.project_scoping`, default on): a pin is tagged to a repo by setting its `project` field to the lowercase `owner/repo` slug (e.g. `acme-org/widget-service`) or bare folder name when no remote is configured — at injection time `ProjectResolver` detects the current repo from cwd (pure filesystem walk) and `PinnedScope.OptsFor` filters accordingly. Untagged (null-project) pins are global and always inject. When no repo is detected the injection is fail-closed to globals only.

Retrieval-quality feedback: `memory_search` returns `{ retrievalId, results }` and `kb_search` returns a top-level `retrievalId`. The assistant can call `memory_feedback` with that `retrievalId` to confirm whether the retrieval was actually used; un-acted retrievals are inferred as misses after a grace window. This drives the `eval_report` metrics and the web UI's "Retrieval quality" card. `memory_feedback` is intentionally assistant-only — it is not exposed to the web UI.

Transcript archive: the three `transcript_*` tools are registered in SQLite and Cortex modes. The archive is off by default; while it is off each answers `{"enabled": false, ...}` with the hint to run `total-recall transcripts enable` in a terminal. `transcript_search` searches the archive by meaning and by words (`query` is required, optional `scope`, `project`, `session`, `since`, `include_automated`, `top_k`; see [Searching the archive](transcripts.md#searching-the-archive)). With no `scope`, `session` or `project`, it searches the current project when the current session is known from its marker (Claude Code and pi) or, under pi with no marker, the repository of the engine's working directory, else everything; `scope: "project"` without `project` and `scope: "session"` without `session` mean the current project and the current session. Its answer carries `currentSession` (`marker`, `guessed` or `none`), `currentSessionRef` (`<host>:<host_session_id>`) and, only when the catch-up of the current session was not complete, `syncNote`. Automated sessions (subagent runs and one-shot runs such as `claude -p`) are not archived by default (`[transcripts] automated = "skip"`), so `include_automated` matters only for automated sessions stored earlier or under `automated = "keep"`; when the current session is an automated one the archive skipped and the scope is that session, the answer has no results and a `note` that says so and how to keep them (see [Automated sessions](transcripts.md#automated-sessions)). `transcript_get` reads the exchanges around a chunk `id` (from a search hit), or a range of a `session` given as `<host>:<host_session_id>` with `from_exchange` and `to_exchange`, with `context` (0 to 10, default 1) exchanges on each side, within `max_tokens` (200 to 20,000, default 2,000); it flags `truncated` and says how to read on (`nextFromExchange`, `nextToExchange`). `transcript_sessions` lists archived sessions newest first (optional `project`, `since` (active since), `before`, `limit`, `include_automated`; it reports `total`, `more` and `automatedHidden`). Reading needs no model and sends nothing anywhere; see [Reading the archive](transcripts.md#reading-the-archive). Before it runs, each of the three brings the newest text of the current session into the archive (text only for `transcript_get` and `transcript_sessions`; `transcript_search` also embeds up to 8 chunks); see [Keeping the current session up to date](transcripts.md#keeping-the-current-session-up-to-date). All three are assistant-only and not exposed to the web UI.

Tasks: `task_create` (1 to 20 `subjects`), `task_update` (`id`, and `status` `pending`, `in_progress` or `completed`, and/or `subject`) and `task_list` keep one list of at most 50 unfinished tasks in the server's memory, dropping the oldest completed ones to make room. Each answers the whole list, and the list is gone when the server stops. It is shared by the main conversation and its subagents, and creating tasks when every listed one is completed starts a new list. They are for a session with no task tool of its own; [the panel](panel.md#tasks) shows them.

Handler implementations live in `src/TotalRecall.Server/Handlers/<ToolName>Handler.cs`. Tool wiring: `src/TotalRecall.Server/ServerComposition.cs → BuildRegistry()`.
