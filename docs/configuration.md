# Configuration

The config file lives at `~/.total-recall/config.toml`. All fields have defaults — you only need to override what you want to change.

```toml
# total-recall configuration

[tiers.pinned]
# The Pinned tier was merged into Hot as a "sticky" flag in 4.0. This section
# is kept as a deprecated alias — its floor_* / project_scoping fields still
# drive the per-turn re-injection of sticky pins. max_content_chars no longer
# applies (sticky entries are unbounded).
floor_enabled = true              # Per-turn pinned-directive floor (UserPromptSubmit re-injection)
floor_every_n_turns = 6           # Re-inject the sticky block at least every N user turns
floor_growth_tokens = 6000        # ...or after ~this many tokens of transcript growth (whichever trips first)
project_scoping = true            # Scope sticky injection by git repo: repo-tagged pins inject only in their repo; untagged pins are global; fail-closed when no repo detected

[tiers.hot]
max_entries = 50                  # Max entries injected at session start
token_budget = 4000               # Max tokens for hot tier injection (sticky pins come off the top)
carry_forward_threshold = 0.7     # Score threshold to stay in hot
max_content_chars = 1200          # Max characters per hot entry (oversize rejected — store a summary or keep it in warm); sticky pins are exempt

[tiers.warm]
max_entries = 10000               # Max entries in warm tier
retrieval_top_k = 5               # Results returned per search
similarity_threshold = 0.65       # Min cosine similarity for retrieval
cold_decay_days = 30              # Idle days before a never-searched warm memory can move to cold

[tiers.cold]
chunk_max_tokens = 512            # Max tokens per knowledge base chunk
chunk_overlap_tokens = 50         # Overlap between adjacent chunks
lazy_summary_threshold = 5        # Accesses before generating summary

[compaction]
decay_half_life_hours = 168       # Score half-life (168h = 1 week)
warm_threshold = 0.3              # Decay score a memory must be below to leave hot (session end) or warm
promote_threshold = 0.7           # Min decay_score to promote (cold→warm, and warm→hot)
promote_min_access = 5            # Min access_count for warm→hot promotion (paired with promote_threshold on decay_score)
warm_sweep_interval_days = 7      # Days between warm-to-cold sweeps (run at session start)

[search]
fts_weight = 0.3                  # BM25 weight in hybrid ranking (0.0 = vector only, 1.0 = FTS only)

[scope]
default = "user:local"            # Scope stored on writes that name none (e.g. "user:paul"); rows with no scope count as it

[regression]
miss_rate_delta = 0.1             # Alert if miss rate increased by this much vs. previous snapshot
latency_ratio = 2.0               # Alert if latency increased by this factor vs. previous snapshot
min_events = 10                   # Minimum retrieval events required on each side before the regression check runs

[updates]
notice = true                     # Tell the user once per host and version what changed (set false to turn the notice off)
check = true                      # Ask GitHub in the background whether a newer release exists, and tell the user once per release; never runs while notice = false (set false to turn the check off)
check_interval_hours = 24         # Minimum hours between answered checks; a failed attempt is retried after an hour (a whole number from 1 to 8760; anything else means 24)

[transcripts]
enabled = false                   # Opt-in transcript archive (off by default)
db_path = ""                      # Empty: the main database; else an absolute path or one starting with ~/
retention_days = 0                # 0 keeps archived text forever; N prunes sessions whose last activity is older than N days, at each session start
allow_remote_embedding = false    # true lets a remote embedding provider embed archive text and queries (set by hand; off: the archive is embedded locally only)
automated = "skip"                # "skip" (default): automated sessions (subagent runs, one-shot runs such as claude -p) are not archived; "keep": they are (set by hand)

[embedding]
model = "bge-small-en-v1.5"      # Embedding model name
dimensions = 384                  # Embedding dimensions
# provider = "local"              # "local" (default) | "openai" | "bedrock"
# endpoint = "https://api.openai.com/v1"   # OpenAI-compatible base URL
# bedrock_region = "us-east-1"             # Bedrock only
# bedrock_model = "cohere.embed-v4:0"      # Bedrock model ID
# api_key = ""                             # or set TOTAL_RECALL_EMBEDDING_API_KEY env var

# --- Skills (optional) ---
# [skills]
# extra_dirs = [
#   "~/my-skills",
#   "/path/to/team-skills"
# ]

# --- Git sync (optional, experimental) ---
# Sync memories across your machines through a private git repository you own.
# `total-recall sync init` or `total-recall sync join <owner>/<name>` sets this up.
# [git_sync]
# remote = "git@github.com:you/total-recall-sync.git"
# branch = "main"
# interval_seconds = 300            # background sync; 0 turns it off; otherwise 30 to 86400
# delete_guard_percent = 20         # 0 to 100
# session_start = "blocking"        # "blocking", "background" or "off"
# session_start_soft_seconds = 10   # 1 to 3600, never above the max
# session_start_max_seconds = 20    # 1 to 3600
# session_start_stall_seconds = 8   # 1 to 3600
# session_end = true
# session_end_seconds = 8           # 1 to 3600

# --- Remote storage (optional) ---
# [storage]
# connection_string = "Host=localhost;Database=total_recall;Username=tr;Password=changeme"

# --- User identity (optional, Postgres only) ---
# [user]
# user_id = "alice"               # or set TOTAL_RECALL_USER_ID env var
```

### Moving warm memories to cold

At session start, once every `warm_sweep_interval_days`, each warm memory's decay score is recomputed and saved. A memory moves to cold when all three hold: it has been idle longer than `cold_decay_days`, no search has ever returned it, and its score is below `warm_threshold`. With the default settings the third follows from the first two; a longer per-type decay (for example `decay_half_life_correction`) can keep a type warm for longer.

Cold memories are still searched by default. The move does not change a memory's last-updated time and is not sent to git sync or Cortex. The first sweep after upgrading moves the whole backlog at once. `session_start` reports the number in `warmSweep.coldDemoted`.

Storing a cold memory's content again as a pinned or hot memory brings it back to hot, and counts as using it.

A session start also gives a search vector back to memories that lack one, up to 50 at a time.

**The update check:** with `updates.check = true` (the default) the server asks GitHub in the background, no earlier than 60 seconds after it starts and only when the last answer is older than the interval, whether a newer release exists, and a host that was already told its version gets one "is available" line per release. After an answer it waits the full `updates.check_interval_hours` before asking again; after a failed attempt it tries again no sooner than an hour later. It never runs while `updates.notice = false`, and a development build never runs it. The request carries only the version you run in its `User-Agent` header; see [PRIVACY.md](../PRIVACY.md). The environment variable `TOTAL_RECALL_NO_UPDATE_CHECK` turns the check off without a config file when it is set to any non-empty value other than `0` or `false` (any case, spaces trimmed); `0`, `false` or empty leave `updates.check` to decide. Codex forwards the variable to its server. Cursor does not pass it to its plugin server (a sanitized environment), so use `updates.check = false` there. A variable set only in an MCP `env` block is not seen by the Claude Code hook that shows the notice, which can still show a release an earlier check recorded.

**Git sync (experimental):** `total-recall sync init` or `total-recall sync join <owner>/<name>` sets `storage.mode = "git"`, saves the repository address and runs the first sync (`--no-sync` leaves it out). Without `--url`, `init` creates a private GitHub repository with your signed-in `gh`; `init --url` and `join` also take a repository address. See [Git sync commands](commands.md#git-sync-commands). While the MCP server runs in that mode it syncs in the background every `interval_seconds`; the first run comes one interval after the timer starts (at server start, or when the server picks up a change), and `total-recall sync now` runs one cycle at once. A server already running on local storage follows changes to `storage.mode` and `[git_sync]` within about 10 seconds, without a restart: it starts, stops or replaces the background sync, and `status` and `session_start` report the new storage name (`sqlite`, `git` or `sqlite (git failed)`, the last with the reason on the server's standard error). A sync in progress under the old settings is cancelled. A new write of the file also makes the server try again after a failed check or a background sync that stopped itself. A `config.toml` that cannot be read or parsed changes nothing. Only these settings are followed: every other one, and a change of storage backend to `cortex` or `postgres` (the running server then stops the sync and reports `sqlite`), needs a restart, and a server that was started on `cortex` or `postgres` follows nothing. The [panel](panel.md#starting-joining-and-leaving) can also join, start and leave. Only memories are synced. It also syncs at `session_start` (a pull before the session starts, set by `session_start` and the `session_start_*` limits, followed after a successful pull by a full cycle that also pushes) and, with `session_end = true`, at `session_end` (a full cycle, waited for at most `session_end_seconds`). These run also with `interval_seconds = 0`; `session_start = "off"` and `session_end = false` stop them. Neither call waits after a network failure under ten minutes old, and `session_end` never waits on Kiro; the sync then goes on in the background. A machine that has not joined is hinted at session start only when the start waits for the run (the default `blocking`), not with `background` or `off`. `session_start_max_seconds` and `session_start_stall_seconds` also limit how long a sync waits for another sync to finish. A value out of range or of the wrong type falls back to the default (an interval from 1 to 29 becomes 30), and a `remote` or `branch` that cannot be used counts as not set. `storage.mode` and every `[git_sync]` key are changed by editing `config.toml` by hand or by the `sync` commands, never by `config_set` or `total-recall config set`. `total-recall sync status` shows the state. A memory in which a token or private key was found is held back from the repository; `total-recall sync unblock <id> [--shown <hash>]` releases its current content on this machine, and with `--shown` only if it is still the content that hash was taken from.

**The transcript archive:** the `[transcripts]` settings belong to the opt-in [transcript archive](transcripts.md), which, once enabled, archives your interactive Claude Code and pi sessions in the background at each session start (or on demand with `total-recall transcripts backfill`), embeds them on your machine and is searched by the assistant with `transcript_search`, read with `transcript_get` and browsed with `transcript_sessions`; the session that is running is brought up to date before each of those tools runs (no setting for it). They are changed by editing `config.toml` by hand or by the `total-recall transcripts` commands (`enable` and `disable` write `enabled`), never by `config_set`, the web UI or `total-recall config set`, which refuse every `transcripts.*` key. `retention_days` (default `0`, keep forever) bounds the archive: when it is a positive number of days, each session-start pass first removes, without asking, the sessions whose last activity is older than that (with their chunks and vectors, a few batches per pass), and the pass, `transcripts backfill` and the sync before a transcript tool skip session files last modified before then; see [Pruning and retention](transcripts.md#pruning-and-retention). `allow_remote_embedding` is enforced: while it is `false` (the default) and `[embedding] provider` is `openai` or `bedrock`, no archive text and no search query is sent to that service and the archive is searched by words only; set it to `true` by hand to let the remote provider embed the archive (the provider must return 384-number vectors). See [the remote embedding rule](transcripts.md#the-remote-embedding-rule). A `db_path` that is present but invalid makes the archive unavailable instead of moving it into the main database. `transcripts.automated` (default `"skip"`) decides whether automated sessions (subagent runs and one-shot runs such as `claude -p`) are archived: under `"skip"` they are not stored (the archive keeps only a text-free record of each skipped file, so it is not read again until it changes), under `"keep"` they are stored and hidden from search unless `include_automated` is true. Sessions already stored keep being updated under either value, so switching loses nothing. Any other value (case and surrounding spaces ignored) is read as `"skip"` and `total-recall transcripts status` says so; like every `transcripts.*` key it is edited by hand only. See [Automated sessions](transcripts.md#automated-sessions).

**Paths with `..`:** on macOS and Linux a data or database path whose `..` leads to two different places is refused; see [Paths with `..` through a symlink](database-location.md#paths-with--through-a-symlink-macos-linux).

**Turning imports off:** at `session_start` the server imports the memories of other AI tools it finds in your user profile, the project docs of its working directory, your Claude Code skills and token usage, and the `import_host` and `skill_import_host` tools and `total-recall import-host` import memories and skills on request. The environment variable `TOTAL_RECALL_NO_IMPORT` turns all of that off when it is set to any non-empty value other than `0` or `false`, so the store holds only what is stored through the tools. It is meant for isolated runs such as [`evals/startup-memory`](../evals/startup-memory/README.md). The `total-recall import-host` command still imports.

**Relocating the database:** set `TOTAL_RECALL_DB_PATH` to an absolute path or `~/`-prefixed path. See [Relocating the database](database-location.md) for cloud-sync and shared-workspace guidance.

**Switching to Postgres:** uncomment the `[storage]` section with your connection string. The binary auto-detects the backend — no code changes, no flag. Pair with `[embedding] provider = "bedrock"` or `"openai"` for remote embeddings. Run `migrate_to_remote` to copy local memories to the shared database with re-embedding.

**Git sync and ssh under Codex and Cursor:** both start the MCP server with a reduced environment, so it has no `SSH_AUTH_SOCK` and ssh may not be able to reach your agent; on Windows, Cursor also passes no `HOME`. Use an ssh key that works without an agent, or an https address with a git credential helper.

## Secrets in output

`config_get`, `config_set`, `total-recall config get`, `total-recall config set` and the web UI Config page hide secrets. `cortex.pat` and `embedding.api_key` show as `***`. A Postgres `storage.connection_string` keeps its host and database and shows its passwords as `***`; one that Npgsql cannot read is hidden whole, and no error repeats it. A password inside `cortex.url`, `embedding.endpoint` or `git_sync.remote` is hidden too, as is the query string of a `scheme://` address. `config.toml` itself keeps the real values.
