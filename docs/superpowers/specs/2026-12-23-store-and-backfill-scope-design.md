# Store a scope on every row, and backfill the unscoped ones

## Intent

Issue #259. `kb_ingest_dir` and `kb_ingest_file` accept `scope` and drop it, so rows are stored with `scope = ''`. The importers, `memory_import` and `memory import` set no scope either. Searches filter by the configured default scope (`[scope] default`, `user:local`), so on a default install `kb_search` returns nothing and `memory_search` does not find imported memories. Reproduced on 4.13.0.

## Goals

1. An explicit ingest `scope` is stored on the collection, its documents and its chunks, and a search with that scope finds them.
2. No write stores an empty or missing scope. It becomes the configured default scope.
3. Rows that already have an empty scope are moved to the configured default scope, so default searches find them.
4. `kb_refresh` (MCP and CLI) keeps the collection's scope.

## Non-goals

- The scope filter in hybrid search running after the top-k cut, which can return fewer results than exist. A separate issue.
- `memory_export` / `memory_import` not carrying `scope`. Imported rows get the default.
- Moving rows when a person later changes `[scope] default`.
- Recovering the scope a past ingest asked for. It was never saved; re-ingesting is the remedy.
- Any change to how search filters, to tool schemas, or to the Cortex server.

## Anti-goals

- A default search that now returns rows stored under a different explicit scope.
- A project-scoped search that returns unscoped legacy rows.
- A startup or `session_start` failure because the backfill failed.

## Constraints

- Schema migrations are frozen SQL without configuration. The backfill needs the configured default, so it is an app-layer data step, not a numbered migration.
- NativeAOT: no F# format strings, no reflection.
- Several hosts, possibly on different versions, share one database.
- The effective default is `[scope] default`; when that is absent or blank it is `user:local`.

## Approaches

| | Approach | Trade-off |
|---|---|---|
| A | Search treats `''` as the default scope; no data rewritten | No migration, but `''` stays as a second spelling of the default in every filter |
| **B (chosen)** | Store a scope on every write and backfill `''` to the default | Clean data and unchanged search; rewrites rows, and git sync pushes the rewritten memories once |
| C | `''` rows visible in every scope | Smallest change, but legacy content leaks into project searches |

The person picked B.

## Design

### One choke point for writes

The storage layer replaces a null, empty or whitespace scope with the effective default, on every insert, and replaces an empty or whitespace scope with it on every update that sets `scope` (a null scope in an update still means "leave it"). This covers SQLite (including the transactional path git sync uses) and Postgres. No caller has to pass a scope for the row to be well formed. Row moves between tiers copy the stored scope unchanged.

How the default reaches the stores (a constructor value or one set at composition) is the builder's choice. It must be impossible to add a store construction that silently writes `''`: the fallback when nothing was configured is `user:local`, never `''`. Every process that writes (server, CLI commands, git sync) uses the same configured value.

### Ingest scope

`FileIngester` passes the scope to `HierarchicalIndex`, which stores it on the collection row, the document row and every chunk row. Omitted, it is the effective default. `kb_ingest_file` into an existing collection with no `scope` uses the default, not the collection's scope.

`kb_refresh`, in the MCP handler and the CLI command, reads the collection row's scope before it deletes and re-ingests, and passes it on.

### Backfill

For every content table, set `scope` to the effective default where it is empty. It changes only `scope`: not `updated_at`, access counts, decay or vectors.

- It runs at `session_start`, before the warm sweep, every time, with no once-only flag, so rows written later by an older engine are fixed too. It must be cheap when there is nothing to do (the `scope` column is indexed).
- SQLite: all six content tables. Postgres: only rows the current user owns, in the tables that hold content.
- A failure logs one `[total-recall]` line to stderr and does not fail `session_start`.
- It prints nothing on success.
- CLI commands run no backfill of their own.

### Git sync

Only memories sync. A memory whose scope the backfill changed is a local change and is pushed once with the new scope. A record without a scope that arrives from a machine on an older version is stored with this machine's default by the choke point, and is pushed once with it.

Known effects, accepted: a machine on an older version that has such a memory pinned gets a pin review item for the change; machines with different configured defaults can change each other's value once. `sync status` and `sync review` need no change. The plan must check, with a test over two clones, that a backfilled or defaulted memory settles: after both sides sync, further cycles push nothing.

## Tests

- An ingest with `scope: "project:x"` through the real ingester and store: collection, document and chunk rows carry it; `kb_search` with `project:x` finds them and a default search does not. (The handler tests use a fake ingester, which is why the drop went unnoticed.)
- An ingest without a scope is found by a default `kb_search`.
- Inserting through each store with no scope, `''` and whitespace stores the default; an update with `''` stores the default; an update with no scope leaves it.
- An import through an importer and through `memory_import` is found by a default `memory_search`.
- A database with `''` rows: after `session_start` they carry the configured default, explicit scopes are unchanged, `updated_at` is unchanged, and a second run changes nothing.
- A configured non-default `[scope] default` is the value written and backfilled.
- Refresh keeps a non-default scope (MCP and CLI).
- Git sync settles (above).
- Postgres tests follow the repository's existing gating for Postgres.

## Documentation

`docs/configuration.md` says what `[scope] default` does: it is stored on writes that name no scope, unscoped rows are moved to it at session start, and changing it later does not move rows. `CHANGELOG.md` is written by release-please.

## Left to the builder

- How the default reaches the stores.
- Where the backfill code lives, and whether it is one statement per table or a shared helper.
