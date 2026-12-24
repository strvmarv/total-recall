# Export and import a large memory database

Issue: #258

## Intent

`total-recall memory export` is how a person backs up or moves their memories and knowledge. On a
large database it fails with `Insufficient memory to continue the execution of the program.` (reported
with about 90,000 knowledge rows, 2.1 GB of content). Export and import must work at any database size,
so that the exported file is a usable backup.

## Why it fails today

- `ExportCommand` reads every row of every table with `IStore.List`, then builds the whole JSON file as
  one string. A .NET string holds about 1 billion characters.
- `ImportCommand` reads the whole file with `File.ReadAllText` and parses it in one piece.
- `ImportCommand` also holds the content of every existing entry in memory to skip duplicates, so it
  fails on a large database even with a small file.
- `--tiers` and `--types` already exist on export, but `CliApp` answers `--help` itself and prints only
  the description, so the reporter could not find them.

## Goals

- `memory export` succeeds on a database of any size, to `--out` and to stdout.
- `memory import` reads a file of any size, into a database of any size.
- The memory either command uses grows with the number of entries only by a small fixed amount per
  entry (an id and a hash), never with the total size of the content. The measure: with the same number of
  entries and ten times the content, peak memory rises by less than 200 MB plus five times the largest entry.
- `memory export --help` and `memory import --help` show their options.

## Non-goals

- The `memory_export` and `memory_import` MCP tools. They return and receive one inline message, which
  needs a different design. Both keep the problem.
- Import speed. Each imported entry is embedded, so a very large import is slow.
- `parent_id` and `collection_id` on imported entries. Import assigns new ids and does not remap
  references; that is unchanged.
- A new file format, compression, or resuming a half-done export.

## Constraints

- The file format stays version 1, with the same fields, for both `--pretty` and compact output. A file
  written before this change imports as before, and `memory_import` still accepts entries from a new
  file.
- The engine is NativeAOT: no reflection serialization (see "No F# format strings" and the AOT notes in
  `AGENTS.md`).
- Import's duplicate rules and tier, sticky and content-type fallbacks do not change.

## Approaches

- **A. Stream the current JSON format (chosen).** Export writes entry by entry as it reads rows; import
  reads the `entries` array one element at a time. Old files and the MCP tools keep working. It needs a
  small buffered reader around `Utf8JsonReader`, because .NET does not stream an array nested in an
  object by itself.
- **B. Add a JSON Lines format.** Streaming is trivial, but it is a second format to maintain, old large
  files would still need A's reader, and `memory_import` could not read it.

The person picked A: one format, and existing files stay importable.

## Design

### Reading rows

The store can return the rows of one table one at a time, in the order `List` returns them today. The
SQLite store reads them from an open reader and never builds the full list. The other `IStore`
implementations do not need a streaming version of their own: a default that goes through `List` is
enough. The two CLI commands use `SqliteStore` directly.

### Export

- Writes the envelope header, then each entry as its row is read, then the closing brackets. Nothing
  holds more than one entry.
- All tables are read inside one read transaction, so the file is a snapshot: an entry the running server
  moves between tiers during the export is neither missed nor written twice. The transaction is deferred
  (`BeginTransaction(deferred: true)`); the default takes the write lock and would block the server.
- With `--out` naming a regular file or a new path, it writes to a temporary file beside the target and
  renames it over the target on success. A failed or cancelled (Ctrl+C) export leaves no partial file and
  does not touch an existing one. A process that is killed outright can leave the temporary file.
- With `--out` naming anything else that exists (a named pipe, `/dev/stdout`, `/dev/null`), it writes
  to it directly. A path under `/dev/` or `/proc/` is always written directly, even when it resolves to
  a regular file (a redirected `/dev/stdout`).
- Without `--out`, it writes to stdout as it goes. A failure part way leaves truncated output, which
  import rejects; the exit code is 1 and the error goes to stderr.
- The count message of `--out` is unchanged.

### Import

- Reads the file in two passes, both streaming. The first checks that the whole file is valid JSON with
  an `entries` array; a bad file is rejected before anything is written, as today. The second imports.
- Duplicates are found by id and by a SHA-256 hash of the content, not by keeping the content.
- Invalid bytes in the text are replaced with U+FFFD, as `File.ReadAllText` does today. The first pass
  decodes every string, so a file that cannot be decoded writes nothing.
- The reader accepts JSON nested at least 128 deep: export nests an entry's metadata three levels deeper
  than it was, and the default limit of 64 can reject a file export wrote.
- An entry larger than the read buffer grows the buffer; only one entry is held at a time.
- `--dry-run` uses the same path and writes nothing.
- A run that is interrupted can be run again: entries already imported are skipped by their content.
  The embedding is made before the row is inserted, so the row, pin and vector writes follow one another
  with no slow step between them. They are not made atomic: a run killed between them can still leave
  that one entry without its pin or vector, as today.
- The encodings that import accepts today stay accepted: UTF-8 with or without a byte-order mark, and
  UTF-16 or UTF-32 with one (Windows PowerShell 5 writes UTF-16 when stdout is redirected to a file).
- Input that cannot be read twice (`/dev/stdin`, a named pipe) is first copied to a temporary file, which
  is removed afterwards.

### An existing `--out` target

Replacing it keeps what writing in place keeps today: a symlink stays a symlink (its target is replaced),
and on Unix the file's permissions stay. A new file gets the permissions it would get today. A temporary
file, which holds the person's memories, is readable only by its owner until it takes the target's mode.
The same holds for import's temporary copy of piped input.

### Help

A command can supply its usage line and options; `<verb> --help` prints them under the description.
Export and import supply theirs.

## Testing

- Existing `ExportCommandTests` and `ImportCommandTests` keep passing.
- The exported file is the same as before for the same data, compact and `--pretty`.
- Export writes incrementally: output arrives in pieces no larger than one entry plus punctuation.
- A failing export with `--out` leaves an existing target file as it was.
- Import of entries larger than the read buffer, and of entries split across buffer boundaries, in
  compact and pretty files.
- A file that is truncated or invalid near its end, or has an undecodable string there, imports nothing.
- A file with invalid UTF-8 bytes and one with deeply nested metadata import.
- Export and import work with a store whose `List` throws, so neither can load a whole table.
- A row moved between tiers during an export appears exactly once.
- `--out` to a named pipe or `/dev/null` writes to it (Unix).
- Once, by hand, recorded in the pull request: export and import of more than 1.5 billion characters of
  content, with peak memory.
- Import of a UTF-16 file and of a UTF-8 file with a byte-order mark, and of input that cannot seek.
- `--out` over a symlink and over a file with restricted permissions keeps both (Unix).
- `memory export --help` and `memory import --help` name the options.

## Left to the builder

- The shape of the streaming method on the store and the names of the new types.
- Buffer sizes.
