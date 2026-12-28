# Connecting to Cortex

Total Recall Cortex is the shared backend platform that adds team knowledge bases, connectors (Jira, Confluence, GitHub), chat/RAG, and a React UI on top of the plugin's memory layer.

In Cortex mode, the plugin operates as a hybrid:
- **User memories** are stored locally (fast reads/writes), synced bidirectionally to Cortex every 300 seconds, with the first run at `session_start`, and pushed at `session_end`. Knowledge base entries you ingest locally, including the project docs imported in the background after `session_start`, are pushed to Cortex the same way, and what that import stored is also pushed when it ends
- **Pinned text is synced; the pin is not** — Cortex has no sticky-pin support yet. A pinned entry is pushed and pulled like any other hot memory, content included, and only the pin flag stays on this machine. So a change or delete made in Cortex also applies to your pinned entry. Do not pin anything you would not store in Cortex
- **Moving to Postgres keeps pins** — `migrate_to_remote` copies pinned entries as pinned. In Postgres mode a pinned entry is never evicted from the hot tier and does not count against `tiers.hot.max_entries`. Entries copied by an earlier version are not changed: pin them again with `memory_pin`
- **Global knowledge** (team KB, connector-ingested data) is queried remotely from Cortex
- **Telemetry** (usage, skill usage, retrieval events, compaction log) is pushed to Cortex for unified dashboards
- **Skills** are synced to Cortex so team members share the same skill library (your local skills are uploaded only when `[skills] auto_import` is on; see [Skills](skills.md))

Configure in your [`config.toml`](configuration.md) (`~/.total-recall/config.toml`):

```toml
[storage]
mode = "cortex"

[cortex]
url = "https://your-cortex-instance.example.com"
pat = "tr_your_personal_access_token"
sync_interval_seconds = 300       # Background sync interval (default: 300)
```

Or via environment variables:

```bash
export TOTAL_RECALL_CORTEX_URL="https://your-cortex-instance.example.com"
export TOTAL_RECALL_CORTEX_PAT="tr_your_personal_access_token"
```

Generate a PAT from the Cortex web UI under Settings → Personal Access Tokens.

With `sync_interval_seconds = 0` there is no periodic sync, and `session_start` sends nothing itself: changes left by an earlier session are sent when the background import ends or at `session_end`.

**Offline resilience:** If Cortex is unreachable, the plugin continues working locally. A persistent sync queue buffers outbound changes and flushes automatically when connectivity is restored.
