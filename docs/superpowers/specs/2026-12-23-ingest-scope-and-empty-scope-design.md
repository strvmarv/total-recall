# Honour the ingest scope, and read an empty scope as the default

## Intent

Issue #259. `kb_ingest_dir` and `kb_ingest_file` accept `scope` and drop it, so rows are stored with `scope = ''`. The importers, `memory_import` and `memory import` set no scope either. Searches filter by the configured default scope (`[scope] default`, `user:local`), so on a default install `kb_search` returns nothing and `memory_search` does not find imported memories. Reproduced on 4.13.0.

## Goals

1. An explicit ingest `scope` is stored on the collection, its documents and its chunks, and a search with that scope finds them.
2. A row stored with an empty scope, existing or future, counts as the default scope when searching and listing.
3. A new write made on this machine stores a non-empty scope.
4. `kb_refresh` (MCP and CLI) keeps the collection's scope.

## Non-goals

- Rewriting existing rows. No migration, no backfill.
- The scope filter in hybrid search running after the top-k cut, which can return fewer results than exist. A separate issue.
- `memory_export` / `memory_import` not carrying `scope`. Imported rows get the default.
- Recovering the scope a past ingest asked for. It was never saved; re-ingesting is the remedy.
- Any change to git sync, tool schemas, or the Cortex server.
- Postgres. Its schema has no `scope` column at all (no Postgres migration adds one, although `PostgresStore` reads and writes it), which is a separate and larger defect to be filed on its own. This change leaves `PostgresStore` as it is.
- Cortex mode `kb_search`, which asks only the remote backend. The knowledge search goals apply to local search.

## Anti-goals

- A default search that returns rows stored under a different explicit scope.
- A search for a non-default scope (for example `project:x`) that returns empty-scope rows.
- Anything that makes git sync see an existing memory as changed.

## Constraints

- NativeAOT: no F# format strings, no reflection.
- Several hosts, possibly on different versions, share one database; an older engine keeps writing empty scopes.
- The effective default is `[scope] default`; when that is absent or blank it is `user:local`.

## Approaches

| | Approach | Trade-off |
|---|---|---|
| **A (chosen)** | Search and list read `''` as the default scope; no data rewritten | No migration and no sync effects; `''` stays as a second spelling of the default |
| B | Store a scope on every write and backfill `''` | Clean data, but git sync shares one timestamp across scope and text, so a backfilled memory can silently overwrite a newer text edit from another machine |
| C | `''` rows visible in every scope | Smallest change, but legacy content leaks into project searches |

The person first picked B, then switched to A when the sync risk was found, and asked that the gaps that create empty scopes be closed too.

## Design

### Reading

Wherever results are filtered by a list of scopes, the list matches an empty stored scope when, and only when, it contains the effective default. That covers hybrid search (`memory_search`, `kb_search`), the store's scoped list (`memory_recent`, CLI `memory recent`), in SQLite. A call with no scope filter is unchanged. The rule is written once and shared, or each place is covered by a test.

`[scope] default` changed later: empty-scope rows follow the new default. That is intended.

### Writing

Ingest: `FileIngester` passes the scope to `HierarchicalIndex`, which stores it on the collection row, the document row and every chunk row. Omitted or blank, it is the effective default, except that `kb_ingest_file` into an existing collection with no `scope` takes that collection's stored scope (the default when that is empty), so a later refresh does not move the file.

Refresh: `kb_refresh`, in the MCP handler and the CLI command, reads the collection row's scope before it deletes and re-ingests, and passes it on. An empty one becomes the default.

Every other local creation: a null, empty or whitespace scope becomes the effective default in `SqliteStore`'s own insert and update methods (not in the shared `SqlRows`, which the transaction path also uses), so importers, `memory_import`, `memory import`, `memory_extract`, Cortex pull and any later caller need no change. An update with a null scope still leaves the stored one. A store that was given no default uses `user:local`, never `''`.

**Exception: git sync.** The transactional store path, which git sync uses to apply another machine's records, stores what the record says, empty included. Filling it in would make the stored entry differ from the record (the plan made before the transaction and the one made inside it would disagree, and a pinned memory could be held as a false pin edit). The read rule makes the empty value harmless.

The effective default is resolved in one place and used by handlers and stores alike; a blank `[scope] default` resolves to `user:local` (today `ResolveScopeDefault` passes a blank string through, and searches would ask for `""`). Every production construction of a `SqliteStore` that writes or filters must use the configured value, in the server and in CLI commands. How it reaches them is the builder's choice, but the plan lists every construction site.

### Known effects, accepted

In Cortex mode, rows pushed from now on carry the default scope where they carried none before.

A memory imported separately on two machines before their first sync, one of them on an older version, differs only in scope (`''` and `user:local`). The ordinary first-sync rules settle it; if it is pinned, that can file one pin review item.

## Tests

- An ingest with `scope: "project:x"` through the real ingester and store: collection, document and chunk rows carry it; `kb_search` with `project:x` finds them and a default search does not. (The handler tests use a fake ingester, which is why the drop went unnoticed.)
- An ingest without a scope is found by a default `kb_search`.
- Rows stored with `''` are found by default `kb_search`, `memory_search` and `memory_recent`, are not found with `scopes: ["project:x"]`, and are found with `["project:x", "user:local"]`.
- The same with a configured non-default `[scope] default`, including an import through a CLI command, and with a blank setting.
- `kb_ingest_file` into a `project:x` collection with no scope stores `project:x`.
- Inserting through `SqliteStore` with no scope, `''` and whitespace stores the default; an update with `''` stores the default; an update with no scope leaves it.
- The git sync transaction path stores an empty scope as empty, and existing git sync tests pass unchanged.
- An import through an importer and through `memory_import` is found by a default `memory_search`.
- Refresh keeps a non-default scope (MCP and CLI).
- `Insert_WithoutScope_DefaultsToEmptyString` (`SqliteStoreIntegrationTests`) pins the old behaviour and changes. That class has the `Integration` trait, which the standard verify skips, so the new tests go in a file without it.

## Documentation

`docs/configuration.md` says what `[scope] default` does: it is stored on writes that name no scope, and rows with no scope count as it. `CHANGELOG.md` is written by release-please.

## Left to the builder

- How the default reaches the stores.
- Where the shared read rule lives.
