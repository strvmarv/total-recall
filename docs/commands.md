# Commands

All commands are routed through the `/total-recall:commands` skill:

| Command | Description |
|---|---|
| `/total-recall:commands help` | Show command reference table |
| `/total-recall:commands setup` | Auto-configure permissions for the total-recall MCP tools (Claude Code only) |
| `/total-recall:commands status` | Dashboard overview |
| `/total-recall:commands search <query>` | Semantic search across all tiers |
| `/total-recall:commands store <content>` | Manually store a memory |
| `/total-recall:commands forget <query>` | Find and delete entries |
| `/total-recall:commands inspect <id>` | Deep dive on single entry with compaction history |
| `/total-recall:commands promote <id>` | Move entry to higher tier |
| `/total-recall:commands demote <id>` | Move entry to lower tier |
| `/total-recall:commands pin <id>` | Pin entry — always injected at session start, never decays |
| `/total-recall:commands unpin <id>` | Clear an entry's sticky flag (it stays in hot as an earned resident) |
| `/total-recall:commands history` | Show recent tier movements |
| `/total-recall:commands recent` | List the newest memories by timestamp |
| `/total-recall:commands lineage <id>` | Show compaction ancestry |
| `/total-recall:commands export` | Export to portable JSON format |
| `/total-recall:commands import <file>` | Import from export file |
| `/total-recall:commands ingest <path>` | Add files or directories to knowledge base |
| `/total-recall:commands kb search <query>` | Search knowledge base |
| `/total-recall:commands kb list` | List KB collections |
| `/total-recall:commands kb refresh <id>` | Re-ingest a collection |
| `/total-recall:commands kb remove <id>` | Remove KB entry |
| `/total-recall:commands compact [--fast]` | Compact the hot tier now (default: model-driven; `--fast`: heuristic sweep) |
| `/total-recall:commands eval` | Retrieval quality metrics |
| `/total-recall:commands eval --benchmark` | Run synthetic benchmark |
| `/total-recall:commands eval --compare <name>` | Compare metrics between two config snapshots |
| `/total-recall:commands eval --snapshot <name>` | Manually create a named config snapshot |
| `/total-recall:commands eval grow` | Review benchmark candidates captured from retrieval misses (`list`, `resolve`) |
| `/total-recall:commands config get <key>` | Read config value |
| `/total-recall:commands config set <key> <val>` | Update config |
| `/total-recall:commands import-host` | Re-run import sync from all host tools |
| `/total-recall:commands update` | Update the plugin to the latest version |
| `/total-recall:commands ui` | Open the built-in web UI (`total-recall ui`) |

Benchmark candidates captured from retrieval misses are reviewed (accepted or rejected) with `eval grow`, which calls the `eval_grow` tool; the CLI forms are `total-recall eval grow list` and `total-recall eval grow resolve`.

## The panel (Claude Code)

`/total-recall-panel sidebar | line | off | status` chooses how the [panel](panel.md) shows, or turns it off. The panel reads its values with `total-recall panel status [--json] [--project-dir <dir>]`, which you can also run yourself; it changes nothing.

## Transcript archive commands

The opt-in [transcript archive](transcripts.md) is managed with the `total-recall transcripts` command line (not the `/total-recall:commands` skill). Once enabled it archives your interactive Claude Code and pi sessions in the background (automated sessions, such as subagent runs and `claude -p`, are skipped unless `[transcripts] automated = "keep"`) at each session start, embeds them on your machine and can be searched by the assistant with `transcript_search`, read with `transcript_get` and browsed with `transcript_sessions`; these commands enable it, fill and embed it on demand, inspect, prune, repair and empty it.

| Command | Description |
|---|---|
| `total-recall transcripts enable` | Turn the archive on (asks first; needs a terminal; the confirmation says that automated sessions are not archived by default) |
| `total-recall transcripts backfill [--host claude-code\|pi] [--no-embed] [--progress json]` | Store your existing interactive Claude Code and pi sessions in the archive and report how many automated ones it skipped (automated sessions are stored only under `[transcripts] automated = "keep"`; every host whose session directory exists, one report per host; `--host` limits it to one), with known secret shapes redacted, then embed the chunks that wait (`--no-embed` skips the embedding; `--progress json` prints JSON lines for a program instead of text; no terminal needed; refuses while the archive is off; safe to repeat; Ctrl+C stops) |
| `total-recall transcripts embed [--retry-failed] [--progress json]` | Turn the chunks that have no vector into vectors, in the foreground, until none is left or Ctrl+C (`--retry-failed` first gives chunks that failed three times a fresh start; `--progress json` prints JSON lines for a program instead of text; no terminal needed; refuses while the archive is off). After an embedding model change it rebuilds the archive's vectors once the memories are re-embedded (with `on_model_change = "auto"`), else says why it stays words only |
| `total-recall transcripts embed --rebuild` | Delete the archive's vectors and embed every chunk again with the running embedder, whatever `on_model_change` says (the way for `warn` and `block`; asks first; needs a terminal; refuses a remote provider without `allow_remote_embedding`) |
| `total-recall transcripts prune --older-than <age>` | Delete the sessions whose last activity is older than `<n>d`, `<n>w`, `<n>m` (30 days) or `<n>y` (365 days), with their chunks and vectors; their older records are not archived again while the file exists (asks first; needs a terminal) |
| `total-recall transcripts rescan` | Apply the current redaction to the stored chunk text and session titles in place (changed chunks are embedded again in the background; no terminal needed) |
| `total-recall transcripts reproject` | Recompute the archived sessions' project keys, chunk header lines and forgotten-project keys after a key-rule or repository change (moved chunks are embedded again in the background; no terminal needed) |
| `total-recall transcripts disable` | Turn the archive off (no terminal needed; what it holds is kept) |
| `total-recall transcripts status` | Show whether it is on, where it is, what it holds and how much of it is embedded (and whether search uses meaning and words or words only) |
| `total-recall transcripts forget --session <host>:<id>` | Delete one session and keep it from being archived again (asks first; needs a terminal) |
| `total-recall transcripts forget --project <key>` | Delete one project's sessions and keep the project from being archived again |
| `total-recall transcripts forget --all` | Delete everything and set a cutoff so nothing older is archived later |
| `total-recall transcripts unforget --session <host>:<id>` / `--project <key>` / `--cutoff` | Allow later archiving again (brings nothing back; asks first; needs a terminal) |

Exit codes: 0 done, 1 failure, 2 usage error or no terminal.

Memory capture, retrieval, and compaction run automatically in the background — see the "Automatic Behavior" section of the `/total-recall:commands` skill.

> **Note:** `/total-recall:commands` is implemented as a Claude Code skill (at `skills/commands/SKILL.md`), not as a slash-command file under `commands/`. The skill handles all `<subcommand>` arguments internally.
