# Git sync: draft acceptance criteria per milestone

Companion to `2026-11-15-git-sync-design.md` (see its "Delivery plan"). A **draft** for the Define step:
each milestone's list is pasted into its GitHub issue and refined there. Every item is meant to be
pass/fail. Where the spec names a table or test group, that is the source of truth.

## 0a. Store groundwork
- [ ] A memory inserted with `CreatedAt` keeps that `created_at`; update options set `scope` and
      `entry_type`; an unknown `source_tool` string parses to none without throwing.
- [ ] A store transaction's insert-with-embedding, move, delete, update, sticky and import-log operations
      commit together or not at all: a failure injected at each step leaves the content rows, vector rows
      and import log exactly as before it began.
- [ ] A store transaction that is disposed without `Commit` rolls everything back.
- [ ] The existing store methods, `MoveAndReEmbed` and their callers behave as before.
- [ ] The same host file imported into two fresh stores yields the same memory id (shared path and each
      Hermes piece), in local mode; knowledge imports keep random ids.
- [ ] A kill between insert and `import_log` write (or between insert and embedding), then a re-run, leaves
      one entry, one embedding, one log row and no error; the Hermes importer finishes the rest of the file.
- [ ] Existing tests change only in import-id expectations.

## 0b. Sync foundations
- [ ] A schema-17 database migrates to 18 with the sync tables and the `import_log(target_entry_id)`
      index; a fresh database ends at the same schema (`SchemaTests`).
- [ ] A record round-trips byte-identically; patching one field group leaves every other byte, unknown
      fields and unknown `ext` namespaces included.
- [ ] Each validation rule (bad id, id not matching file name or shard, over 1 MiB, unknown format, tier,
      entry type or source, over 256 tags, unparsable stamp) rejects without throwing; `sticky` with a
      colder tier reads as hot.
- [ ] Stamps order correctly under a slow clock, a fast clock, equal times on two machines and counter
      overflow; a stamp more than 24 h ahead is not adopted; an own clock more than 24 h ahead is reset.
- [ ] Every row of the whole-entry, no-base and field-wise tables has a named test; folding the same
      records in every arrival order (up to four events) gives one result; applying twice changes nothing.
- [ ] AOT publish adds no warnings.

## 1a. Transport and setup (CLI; verbs not advertised yet)
- [ ] Against a bare repository: `init --url` writes `manifest.json` (with `repo_id`) and `.gitattributes`
      on the configured branch and sets git mode; `join` validates the manifest; `leave` sets local mode
      and deletes nothing.
- [ ] Opening the store in git mode runs no git network command; a missing remote or missing `git` falls
      back with `sqlite (git failed)`.
- [ ] With global `commit.gpgsign`, `core.hooksPath`, `init.defaultBranch` and `core.autocrlf=true` set,
      init and join succeed without prompts and commit identical bytes on Windows and Linux.
- [ ] A hung git process is killed at the hard timeout; a credential or host-key prompt becomes an error.
- [ ] A second process reports `busy`; killing the lock holder frees the lock.
- [ ] Public check: 200 refuses; 404 proceeds; an error warns once and proceeds; a non-GitHub host is
      skipped with one notice; no second request within 24 h.
- [ ] `config_set` (MCP and web) and CLI `config set` refuse `storage.mode` and `git_sync.*`.
- [ ] A never-joined remote, a new `repo_id`, and a moved or copied data directory (host check) each return
      `not-joined` with no git network call; a hostname change alone does not.
- [ ] A same-repository re-join keeps rows, `L` and the clone (the clone is renamed to the new URL's
      path); conflict rows survive any join.
- [ ] Symlink and submodule tree entries and paths outside `memories/<shard>/<id>.json` are never read as
      records.
- [ ] No `git push` in the suite carries `--force`, `-f` or `--force-with-lease`.
- [ ] The scanner's token and private-key detectors can be selected; an email address is not blocked.

## 1b-i. Cycle core
- [ ] A store, text edit, tag edit, pin and promotion on A reach B after one cycle each; a cycle with no
      change makes no commit.
- [ ] An offline Monday edit loses to a Wednesday edit and beats a Tuesday edit when all sync on Friday.
- [ ] A tag edit and a text edit merge without a conflict item.
- [ ] B's demotion is never pushed and survives a pull; A's later re-promotion moves B up; a pulled entry
      survives B's first sweep.
- [ ] After a kill between push and bookkeeping, the next cycle makes no duplicate commit, keeps a tag
      another machine added meanwhile, pushes an edit made after the kill, and pushes a deletion made
      after the kill.
- [ ] A commit left by a failed push is never published later (also on the head-equals-`L` path).
- [ ] An edit made by another process between scan and apply is not overwritten; no push follows an
      incomplete apply.
- [ ] A record that makes apply throw does not stop other pushes, is listed with an attempt count, is
      retried every cycle even when the remote head is unchanged, and a local edit to that entry is not
      pushed until it reconciles.
- [ ] With rows wiped and the clone intact, rows intact and the clone lost, or both lost: no remote record
      is overwritten, nothing is deleted, differing texts go to conflict review, and a base-less row whose
      record is unchanged in R is merged and not pushed blind.
- [ ] A restored database backup applies newer remote text and unpins, including its own later pushes.
- [ ] A pending or declined pin, a held `pin-edit` and a local demotion never change the record; a sticky
      patch never yields sticky with a colder tier.
- [ ] A memory retyped to knowledge leaves sync with no deletion; retyped back, remote changes made
      meanwhile are merged, not overwritten.
- [ ] An oversized entry and an ineligible id are listed and not pushed.

## 1b-ii. Deletions
- [ ] A forget on A deletes on B. B's unpushed tag, project or promotion change does not keep it;
      B's unpushed text edit keeps it on both machines, in either push order; B's pending pin holds it
      (see the pin item below).
- [ ] A forgotten memory is not re-inserted by a re-import on a new machine, a promotion elsewhere, a
      same-text restore elsewhere, or older text after a reset.
- [ ] A pin that is sticky on B is held (not deleted) when another machine deletes it.
- [ ] More than max(10, 20 %) deletions in one direction: none applied, each held, the cycle reports
      `done` with a count, and other changes still push.
- [ ] A hand-reset remote (six of nine records, and one case above the guard), after two cycles per machine
      with an unrelated push between: nothing deleted locally, each vanished record held, each reverted
      group republished from its base value, and B's declined pin does not unpin A.
- [ ] A push that fails after an unproven apply still republishes the reverted groups next cycle.
- [ ] A held entry is not written back by a tag, pin or promotion while unanswered.
- [ ] `sync init --url <new repository>` on a machine with rows deletes nothing; a blocked, never-pushed
      entry survives a lost clone; an entry added and deleted inside one catch-up is deleted.

What 1b-ii leaves for 1b-iii to rely on (from `2026-11-19-git-sync-deletions-design.md`; answering held
items moved to 1b-iii, see that section):

- A held deletion is one `git_sync_review` row per entry with `kind = 'held-delete'` and `state = 'open'`
  (1b-ii creates only open items and deletes an item when it closes it; it never leaves an answered one).
- `direction` is `remote` (the record is gone from the repository, the entry is kept here) or `local` (the
  entry is gone here, the record is kept in the repository).
- `payload_json` is `{"cause":"guard"}`, `{"cause":"unproven"}` or `{"cause":"sticky"}`; `machine` is NULL;
  `arrived_at` is the applier clock in milliseconds.
- `record_hash` is the blob id of the record in the repository at the pull that held it: set for a `local`
  hold, NULL when the repository has no record (a `remote` hold). The text of a `local` hold for a restore is
  the row's `base_json`.
- 1b-ii closes an item only when the situation it was opened for is over (`SyncMerge.decide`'s
  `CloseHeldDelete`: a `remote` item when the record reappears or the entry is gone; a `local` item when the
  entry exists again, the record is gone, or newer text re-inserts it) or a pending text edit saves the entry;
  an open item is otherwise never re-decided (not when the guard count falls, not by a later proven pull).
- A repush of reverted groups whose base has a `source` this version cannot parse keeps the repository
  record's `source` (the patch cannot write the unparsed text, and clearing it would lose a source).

## 1b-iii. Review and secrets
- [ ] `accept` and `restore` work in both directions; `restore` never yields a sticky entry; bulk forms
      refuse without a terminal.
- [ ] Answering some held items leaves the rest held.
- [ ] A pin from A is an ordinary hot entry on B and absent from the pinned block until approved; approval
      with the shown hash pins without a push; a stale hash is refused; decline does not unpin A; a remote
      unpin applies.
- [ ] A remote edit to a memory pinned on B is held; decline re-asserts B's text; a tag edit while held
      does not push the old text.
- [ ] Every insert from a sticky record (pull, restore, edit beating a delete) yields a non-sticky entry
      and a `new-pin` item.
- [ ] Two text edits leave the later one on both machines and the loser in `sync review`; `keep`, `swap`
      and `merge` each leave the stated text on both machines; a second conflict on one entry keeps both
      losing texts.
- [ ] A token or private key blocks only that entry and is listed; `sync unblock` releases it;
      `git@github.com` text is not blocked.
- [ ] Pulling a record whose origin hash matches a different local legacy import creates no duplicate; a
      third machine whose non-canonical record disappears ends with the canonical entry, tier, tags and
      pin carried.
- [ ] A newer manifest format stops sync, is reported and writes nothing; a corrupt clone is sidelined and
      re-cloned once per process with nothing deleted.
- [ ] `status` shows the `sync` block; the sync verbs become advertised only when this milestone merges.

### 1b-iii part 1. Secret block and `sync unblock` (#161)
- [ ] A token or private key in a memory's text, tags, project or scope blocks only that memory: its row is
      marked `secret-detected`, it is listed by `sync status` (at most 20 ids, ordinal, then "and N more";
      active rows only), and no push writes it, while every other memory pushes. With two machines, the token
      is in no object of the repository and the other machine receives every other memory.
- [ ] `sync unblock <id>` (hidden) releases it on this machine only, and refuses when the memory changed after
      the block; a later edit, including a token added in a tag after an unblock, is checked and blocked again.
- [ ] `git@github.com` and plain addresses such as `noreply@example.com` are not blocked.
- [ ] A restored, swapped or merged text (any text the apply writes after the scan) that holds a token is not
      pushed: the push re-checks every entry it is about to write.
- [ ] The secret reason replaces a writer reason and is never cleared by the writer; a clean re-scan lifts it.
- [ ] A blocked memory still takes part in the pull: a remote change to it that does not conflict is applied.
- [ ] The cycle's tests still pass and nothing calls the cycle.

### 1b-iii part 2. Answering held deletions (#162)
- [ ] Given a deletion that another machine made and that sync held back (the memory is still here), when the
      person accepts it, then the memory is deleted here, whether it was held because of the safety limit,
      because the repository could not be proven, or because the memory is pinned.
- [ ] Given such a held deletion of a memory that was edited here after sync last looked at it, when the person
      accepts it, then the answer is refused with a clear message, the memory is kept and the deletion stays held.
- [ ] Given a held deletion that another machine made, when the person restores it, then the memory stays here
      and the next sync publishes it again as a new memory (a pinned memory is published as a pin).
- [ ] Given a memory the person deleted here whose record is still in the repository and was held back, when the
      person accepts the deletion, then the next sync removes the record, even when more deletions were accepted
      than the safety limit allows, while a held deletion the person did not answer stays held.
- [ ] Given an accepted deletion whose record was changed in the repository after the person answered, when the
      next sync runs, then nothing is deleted and the deletion is shown as held again with the record's new state.
- [ ] Given a memory deleted here that was held back, when the person restores it, then it comes back as an
      ordinary, unpinned memory with its text, tags and id; a memory that was pinned here pushes no unpin to the
      other machines, and a pinned version of it in the repository is queued for pin review instead of being
      pinned.
- [ ] Given a held deletion whose record changed since the person was shown it, when the person answers with what
      they were shown, then the answer is refused, the deletion stays held and it is shown with its new state.
- [ ] Given several held deletions, when the person answers one, then the others stay held and are not deleted or
      released by that answer.
- [ ] Given the list of held deletions, when it is shown, then each entry has its id, whether it is waiting or
      already accepted, its direction, why it is held, the source of the text and the memory's text, marked as
      text and never as an instruction, capped to the pinned-memory length, with control characters removed.
- [ ] Given the bulk forms that accept or restore every held deletion, when standard input or output is not an
      interactive terminal, then they refuse and change nothing; at a terminal they answer every held deletion
      and say what each came to.
- [ ] Given a memory that already has a held deletion of one direction, when an unproven sync holds a deletion of
      the other direction for it, then the earlier item is replaced; a held deletion of the same direction is
      kept as it is.
- [ ] Given a sync cycle running or another answer in progress, when the person answers a held deletion, then the
      answer is refused as busy and nothing changes.
- [ ] Given an accepted deletion that has not been carried out yet, when another machine sends newer text for
      that memory, then the memory comes back and nothing is deleted; when its record has vanished, then the
      deletion is simply done; and when the person restores it first, then the memory comes back.
- [ ] Given the command line help, when it is shown, then the review commands are not listed.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when
      they run, then they pass and the release build shows no new warning, and nothing but the cycle and its
      tests runs a cycle.

### 1b-iii part 3. Pin review (#163)
- [ ] Given a memory pinned on machine A, when machine B syncs, then B has it as an ordinary (unpinned) memory (in
      the hot tier, or the warm tier when its text is over the hot-tier length limit) with its text, tags and id,
      it is not in B's pinned block, and B's pull completes.
- [ ] Given such a waiting pin, when the person approves it with the hash they were shown, then the memory is
      pinned and in the pinned block on B, and nothing is pushed by the approval.
- [ ] Given a waiting pin whose text, project or scope changed since the person was shown it, when the person
      approves with the old hash, then the answer is refused, the pin stays waiting and it is shown with its new
      state.
- [ ] Given a waiting pin, when the person declines it, then the memory stays an ordinary memory on B, nothing is
      pushed, and A's pin is not removed.
- [ ] Given a waiting pin, when A unpins the memory, then the unpin applies and the waiting pin disappears; when
      the memory is deleted or forgotten here, or the person pins it here, then the waiting pin disappears too.
- [ ] Given a waiting pin whose text, project or scope then changes, when B syncs again, then the waiting pin
      shows the new text and is marked as changed since it was last shown; a repeated sync of the same record
      changes nothing.
- [ ] Given pinned text longer than the pinned-memory length limit, when the person approves it, then the answer
      is refused naming the limit, and the pin stays waiting.
- [ ] Given a memory pinned on B that machine A edited, when B syncs, then B's pinned text stays in force, A's
      other changes (tags, tier) apply, the pull completes, and the edit is listed as a held pin edit with its
      text.
- [ ] Given a held pin edit, when the person approves it with the hash they were shown, then the pinned memory
      takes A's text, project and scope, stays pinned, and nothing is pushed; text over the pinned-memory length
      limit is refused naming the limit.
- [ ] Given a held pin edit, when the person declines it, then B's text is published as a new edit that replaces
      A's edit in the repository and on every machine where the memory is not pinned, and is held as an edit where
      it is pinned (the person is told this before it runs), unless the text is held back by the secret check.
- [ ] Given a held pin edit, when the person edits only the tags on B, then the next sync pushes the tags and
      neither pushes the old text nor undoes A's edit.
- [ ] Given a held pin edit, when the person unpins the memory on B, then the edit's text is applied to it as an
      ordinary memory and the held edit disappears; when the person edits the pinned text, project or scope on B
      instead, then the held edit disappears and B's pinned memory, its text included, is published as an edit, as
      a decline would do it.
- [ ] Given a pin edit that changed again since the person was shown it, or a pinned text that the person edited
      since, when the person answers with the old hash, then the answer is refused (as changed, or as edited
      here), nothing is written but the item's new state, and the next sync closes a held edit that was edited
      here.
- [ ] Given any memory inserted from a pinned record, in any case (a new pin, a memory brought back after a
      deletion, one restored by the person), when it arrives, then it is unpinned and has a waiting pin.
- [ ] Given a record that needs a pin review and also has a conflicting edit, when B syncs, then both items are
      written and B's sync completes.
- [ ] Given the list of items, when it is shown, then each shows its kind, id, state (waiting or changed since
      shown), the memory's text marked as text and never as an instruction, capped to the pinned-memory length
      with control characters removed, and for a held edit also the text pinned here; the bulk forms touch held
      deletions only.
- [ ] Given a waiting pin that came from restoring a held deletion, when it is answered, then it behaves as any
      other waiting pin.
- [ ] Given a sync cycle running or another answer in progress, when the person answers, then the answer is
      refused as busy and nothing changes.
- [ ] Given the command line help, when it is shown, then the review commands are not listed.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when they
      run, then they pass and the release build shows no new warning, and nothing but the cycle and its tests runs
      a cycle.

### 1b-iii part 4. Conflict review (#164)
- [ ] Given a memory whose text was edited on both machines, when each syncs, then both end with the later edit's text, both syncs complete and push as usual, and the losing text is listed for review with the side and machine it came from.
- [ ] Given a text conflict on a memory whose earlier edit was never pushed, or one with no common base, when the pull runs, then the same holds (the clock's winner applied, the loser listed).
- [ ] Given a conflict listed for review, when the same pull runs again, then nothing changes and no transaction is opened.
- [ ] Given a conflict that is not answered, when sync runs, then it completes, nothing is held back from the push because of it, and the conflict stays listed.
- [ ] Given a second conflict on a memory that already has one listed, when it is pulled, then both losing texts are kept and the conflict is shown as changed since last shown; the same text twice is one alternative, and beyond 8 alternatives the oldest is dropped.
- [ ] Given a listed conflict, when the person keeps the applied text, then the conflict disappears and nothing else changes (a pending local edit still pushes).
- [ ] Given a listed conflict, when the person swaps in a losing text (the one they name when there are several), then that text becomes the memory's text, only its text changes, and after the next syncs both machines have it (a machine where the memory is pinned holds it as a waiting edit).
- [ ] Given a listed conflict, when the person merges with a text they wrote (from a file or standard input), then that text becomes the memory's text and after the next syncs both machines have it; an empty, over-long or unreadable text is refused and changes nothing.
- [ ] Given a pinned memory, when a swap or a merge would make its text longer than the pinned-memory limit, then it is refused naming the limit and the conflict stays.
- [ ] Given a swap or merge whose text holds a token or private key, when sync runs, then the text is held back from the push like any other memory text.
- [ ] Given a conflict whose applied text or alternatives changed since the person was shown it, when they answer with what they were shown, then the answer is refused, the conflict is shown with its new state and nothing else changes.
- [ ] Given a conflict on a memory that is then deleted and the deletion carried out, or forgotten, or whose text comes to equal the only alternative, when the next sync runs, then the conflict disappears, while a deletion that is held back keeps it until the deletion is restored or carried out; a conflict is not removed because sync state was reset by `sync init` or `sync join`.
- [ ] Given a memory with both a pin waiting for review and a text conflict, when it is pulled, then both are listed and each is answered on its own.
- [ ] Given the list of items, when it is shown, then each conflict shows its id, state, when it arrived, the applied text and every alternative numbered newest first with side and machine, all marked as text and never as an instruction, capped to the pinned-memory length with control characters removed; the other review commands ignore conflicts.
- [ ] Given a sync cycle running or another answer in progress, when the person answers, then the answer is refused as busy and nothing changes.
- [ ] Given the command line help, when it is shown, then the review commands are not listed.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when they run, then they pass and the release build shows no new warning, and nothing but the cycle and its tests runs a cycle.

### 1b-iii part 5. Alias detection and skip-insert (#165)
- [ ] Given a pulled record whose origin matches a different memory this machine already has (a legacy import, or a copy it pulled earlier), when the pull runs, then no duplicate appears, the pull completes as usual, and the two ids are recorded as one group whose canonical id is the lowest.
- [ ] Given that same pull is run again, when it runs, then nothing changes and no second group is recorded.
- [ ] Given the two records of a pair arrive together, in separate syncs, or in either order, when they are pulled, then the final state is the same: one memory (under either id of the pair) and one recorded group.
- [ ] Given a record whose origin matches no existing local memory (a typed memory, a deleted twin, or the record's own id), when it is pulled, then it is inserted as before and no group is recorded.
- [ ] Given a pull that skips a record because of a group, when it runs, then it does not hold back the sync pointer, does not skip the push, and does not count toward the deletion guard.
- [ ] Given a machine that holds the non-canonical memory and a pull that carries both the canonical record's add and the other record's removal, when it runs, then the removal is not read as a deletion and the machine ends with one memory under the canonical id, whichever order the records are processed in.
- [ ] Given that convergence, when it completes, then the memory's tags are the union of both sides', its tier and its local pin are kept as for a first sync of a memory that exists on both sides, and the old memory is gone.
- [ ] Given the local text differs from the canonical record's, when it converges, then the canonical text is applied and the local text is listed for review as a conflict; and when the local memory is pinned, the pin text stays and the canonical text waits as a held edit for review.
- [ ] Given the canonical record is pinned and the local memory is not, when it converges, then the memory stays unpinned and the pin goes to pin review.
- [ ] Given the old memory had listed conflicts or waiting pin reviews, when it converges, then its earlier losing texts are listed on the canonical memory (within the review limit, the newest local text always kept) and its waiting pin reviews are removed.
- [ ] Given an open group whose canonical record is also gone, when the other record disappears, then nothing is deleted, no deletion is held, and the memory is kept.
- [ ] Given a group whose old memory has a held deletion waiting for the person, when the other record disappears, then the person's pending question stands and nothing is decided for them.
- [ ] Given a group whose shared memory already exists on this machine, or a group with several memories on this machine whose other records disappear together, when it is pulled, then only one memory converges and the others are kept (never deleted because of an open pair).
- [ ] Given a pull that cannot prove its history (a first or reset pull), when it meets a group, then the skip is decided the same way and a convergence still carries every local text, tag, tier and pin.
- [ ] Given a convergence that fails part-way, when the pull ends, then nothing was changed and the next pull tries again.
- [ ] Given the other record reappears after convergence, when it is pulled, then it is skipped as a group member and no memory is inserted under its id.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when they run, then they pass and the release build shows no new warning, and nothing but the cycle and its tests runs a cycle.

### 1b-iii part 6. sync now, the sync block and the verbs (#166)
- [ ] Given a joined machine with local changes and a reachable repository, when `sync now` runs, then the changes are pushed, other machines' memories are applied, the report names the counts, and it exits 0.
- [ ] Given a second machine on the same repository, when both run `sync now`, then each ends with the other's memories and no duplicate.
- [ ] Given a pull that holds a deletion (guard or unproven), when `sync now` ends, then it exits 3 and says how many deletions wait; after the deletion is answered and `sync now` runs again, it exits 0.
- [ ] Given a repository whose manifest has a newer format, when `sync now` runs, then it exits 4 with "update total-recall", nothing is applied or pushed, no memory changes, the repository is unchanged and the last success is kept.
- [ ] Given a machine that never joined, has no remote or no database, or whose repository was recreated, when `sync now` runs, then it exits 5, and where nothing was joined (and the database has no pending write-ahead log) it creates, migrates and locks nothing.
- [ ] Given `storage.mode` is not `git` (also after `sync leave`), when `sync now` runs, then it refuses with `wrong-mode`, exits 1 and creates or locks nothing.
- [ ] Given another process holds the sync lock, when `sync now` runs, then it exits 1 with `busy` and records nothing.
- [ ] Given a public GitHub repository, when `sync now` runs, then it refuses with `public-repo` before any cycle.
- [ ] Given Ctrl-C during `sync now`, when the cycle stops, then nothing is recorded as a success or an error and it exits 1 with `cancelled`.
- [ ] Given a damaged clone, when `sync now` runs, then the clone is moved aside (nothing deleted), cloned again, the report names where it went.
- [ ] Given any state, when `sync status` runs, then it shows last success, last error, rejected records, ineligible ids, apply failures, pins awaiting review, conflicts, held deletions, clock warnings and damaged clones kept, after the existing setup lines, and creates nothing.
- [ ] Given git mode, when the `status` tool runs, then its `sync` field carries the same counts as `sync status`, and its `storage` field says `git`.
- [ ] Given any other mode or a failed git mode, when the `status` tool runs, then `sync` is null and `storage` names the mode.
- [ ] Given a last error that quotes repository text, when either status form shows it, then it is one sanitised line of at most 500 characters, and no memory text appears in either form or in the `sync now` report.
- [ ] Given a conflict loser longer than the review cap, when `sync review show <id> --loser <n>` runs, then the whole text prints between the data delimiters, and its shown hash answers `keep`, `swap` and `merge` as before.
- [ ] Given a merged or swapped text that would make the memory's record exceed the size limit, when `sync review merge` or `swap` runs, then it refuses with `bad-merge-text` and changes nothing; a text it accepts is never blocked as too large by the next `sync now` while the memory's tags, project, scope, source, pin and tier are unchanged.
- [ ] Given the top-level help, when it is printed, then the `sync` group appears, and `sync --help` lists `init`, `join`, `leave`, `now`, `status`, `unblock` and `review`.
- [ ] Given the source tree, when the automated checks run, then exactly one composer runs a sync cycle: `GitSyncRunner`.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when they run, then they pass and the release build shows no new warning.

## 2. Automatic sync
- [ ] Only the MCP server runs the timer; the CLI and web UI never start one.
- [ ] A remote whose head equals `L` costs one `ls-remote` and no fetch.
- [ ] A hung remote ends the wait within the stall limit plus 1 s; a progressing remote is waited for up to
      the ceiling and not beyond it plus 1 s; a remote projected past the ceiling returns `continuing`
      (the projection itself is milestone 3; before it, the ceiling alone decides).
- [ ] Entries apply pins first, then hot, warm, cold; a cut-off pass resumes with exactly the remainder.
- [ ] `background` returns without waiting; `off` runs no cycle at start.
- [ ] A host file already received by the pull is not imported again in the same `session_start`.
- [ ] The smoke test is skipped after a wait over the soft limit and runs at the next start.
- [ ] A `session_start` within ten minutes of a network failure does not block.
- [ ] The `session_end` cycle returns within `session_end_seconds`.
- [ ] Every state returns the `sync` block with its listed fields; arrivals are reported once.
- [ ] `sync_review` is listed in every mode and in `catalog.json`, answers "not active" outside git mode,
      is unreachable from the web API, and has no bulk action.
- [ ] With no `SSH_AUTH_SOCK` and no `HOME`, a cycle reports `needs-auth` with no prompt and no hang.
- [ ] No tool call fails for any row of the failure table; `demote` says other machines keep their tier;
      every host's startup text carries the sync and pin-review wording.
- [ ] The whole `session_start` stays under 60 s in a test with a slow fake remote and an artificially slow
      smoke test.

### 2 part 1. Runner and scheduler (#182)
- [ ] Given the runner refactor, when `sync now` runs, then its refusals, exit codes, report lines and lock release are unchanged (`SyncNowServiceTests`, `SyncNowServiceCycleTests` and the Cli `SyncCommandTests` pass unedited).
- [ ] Given the source tree, when the automated checks run, then exactly one composer runs a sync cycle: `GitSyncRunner` (behind `sync now` and the MCP server's timer).
- [ ] Given every row of the runner's ending table, when a run ends, then it carries exactly one ending name (`done`, `not-joined`, `format-too-new`, `needs-auth`, `skipped`, `busy`, `public-repo`, `no-git`, `failed`, `refused` or `cancelled`) and the row's line.
- [ ] Given git mode with `interval_seconds` above 0, when the MCP server starts, then the first timer sync runs one interval after start and none at start; `interval_seconds = 0` starts no timer.
- [ ] Given a `public-repo` or `no-git` ending, when the timer sees it, then it writes one line and the timer stops for the rest of the process.
- [ ] Given a stored network failure less than ten minutes old, when the timer ticks (also after a restart), then the sync is `skipped` with no git command, no lock and no read-write open, and the next wait is the interval or until ten minutes after the failure, whichever is later.
- [ ] Given the CLI, the web UI, `dump-catalog` or a non-git mode, when they run, then no timer is started: only `Program.RunServeAsync` starts it, in exact `git` mode.
- [ ] Given any timer sync, when it runs, then nothing is written to standard output.
- [ ] Given a sync still running at shutdown, when the server stops, then no database connection is closed under the live run.
- [ ] Given no `HOME` and no `SSH_AUTH_SOCK`, when a sync meets a repository that asks for credentials, then it ends `needs-auth` with no prompt and no hang.

### 2 part 2. Pull-only mode, progress and apply order (#183)
- [ ] Given a pull-only run, when it applies the repository, then it pushes nothing, and a later full run pushes the local change.
- [ ] Given a remote whose head equals the last synced commit, when a pull runs, then it asks with one `ls-remote` and makes no fetch.
- [ ] Given a pull cut off part-way, when it runs again, then it applies exactly the remainder: removed memories, then pins, hot, warm, cold and the rest.
- [ ] Given more changed records than the 64 MiB pre-read bound holds, when a pull applies them, then those past the bound are visited in id order and still applied.
- [ ] Given a running sync, when fetch progress arrives, a record is read ahead or an entry is visited, then its progress advances.
- [ ] Given a sync lock held elsewhere, when a run waits for it, then its progress reads `lock`.
- [ ] Given a large fetch, pre-read or apply, when `sync now` or the timer runs it, then `[total-recall]` progress lines go to standard error at most every 2 seconds, and a pull with nothing new prints none.
- [ ] Given a holding pacing hook, when the apply reaches the next entry, then nothing more is applied until the hold is released, and the pass then finishes.
- [ ] Given a held pass, when it is cancelled, then it ends `Cancelled` and records nothing further.
- [ ] Given no pacing hook, when a pull applies, then nothing waits and each entry gets the decision it got before.
- [ ] Given two pulls that bring in memories, when the arrivals are read, then their counts are added up and there are at most 50 previews.
- [ ] Given a pass cancelled part-way, when the arrivals are read, then they hold what it applied.
- [ ] Given the apply-order change, when the existing apply, pull, review and cycle tests run, then they pass unedited.
- [ ] Given a memory removed and added again under a higher id with the same import origin, when a pull applies it, then the old one is deleted and the new one is inserted.

### 2 part 3. session_start and session_end (#184)
- [ ] Given two joined machines, when a memory stored on machine A has been synced out and a session starts on machine B with default settings, then the memory is in B's store and the start reports what arrived, from which machine, with previews.
- [ ] Given a session start that pulled memories, when the host's own memory files are imported in the same start, then a memory that just arrived is not imported a second time.
- [ ] Given a network that hangs, when a session starts, then sync adds no more than the stall limit plus one second; given one that keeps progressing, no more than the hard ceiling plus one second, and the start says sync is continuing while it finishes in the background.
- [ ] Given a network failure under ten minutes old, when a session starts or ends, then neither waits for sync.
- [ ] Given each way sync can end, when a session starts or ends, then the result names it and the call succeeds.
- [ ] Given waiting pins, pin edits, conflicts or held deletions, when a session starts, then their number is reported and each pin, pin edit and conflict is shown with its text (up to 50, the rest counted), a pin edit beside the text pinned here.
- [ ] Given arrivals that were reported, when the next session starts, then they are not reported again, and nothing that arrived in between is lost.
- [ ] Given blocked memories, waiting items, a machine that has not joined, or a sync that has been failing or has not succeeded for over an hour, when a session starts, then a hint says so and what to run.
- [ ] Given the session-start setting `background`, when a session starts, then it does not wait; given `off`, then no sync runs for that start while the timer keeps running.
- [ ] Given session-end sync is on, when a session ends, then changes made in the session are synced within the configured number of seconds, or the work goes on in the background and the result says so; given it is off, nothing runs.
- [ ] Given Kiro, which ends a "session" after every turn, when session end runs, then the sync starts in the background and the turn is not held up.
- [ ] Given a storage mode other than git sync, when a session starts or ends, then nothing syncs and the two new result fields are empty.
- [ ] Given the existing automated checks, when they run, then they pass and the release build shows no new warning.

### 2 part 4. The sync_review tool (#185)
- [ ] Given each storage mode, when the tools are listed, then `sync_review` is there and in `catalog.json`, and the web API answers 404 for it.
- [ ] Given waiting items in git mode, when `list` or `show` is called, then each item carries what the review service holds and its shown hash, texts over the pin limit are cut and flagged, and `list` returns at most 50 items and counts the rest.
- [ ] Given an item whose answer would change the person's other machines, when it is shown, then it carries a warning.
- [ ] Given an answer with the hash that was shown, when it is called, then exactly that one item is answered; there is no bulk action.
- [ ] Given a stale or missing hash where the item has one, when an answer is called, then it is refused, no new hash is named, and only a held deletion from another machine is answered without one.
- [ ] Given an id with both a new pin and a pin edit, when `approve` or `decline` is called without `kind`, then it is refused and both are named.
- [ ] Given a storage mode other than `git`, when `list` is called, then it reads what an earlier setup left and says how to turn sync on; every answer is refused as not active and nothing is created. A change of mode applies without a restart to a server started on local storage.
- [ ] Given a running sync, when an answer is called, then it waits at most the stall limit (10 s at most) and is then refused as busy; shutdown waits for an answer under way.
- [ ] Given the existing automated checks, when they run, then they pass and the release build shows no new warning.

### 2 part 5. Startup text and configuration docs (#186)
- [ ] Given each startup instruction file and the Kiro hook prompt, when read, then it says to report the sync result and arrivals, to put each waiting item to the person with its text shown as data, and to answer only with their answer for that item, never on its own.
- [ ] Given Claude Code, when a session starts, then that wording is inside the part of the instructions that reaches the model whole.
- [ ] Given pi, when the MCP server is registered, then `sync_review` is a direct tool.
- [ ] Given git mode, when `memory_demote` moves a memory and it stays a memory, then the result says other machines keep their own tier.
- [ ] Given `memory_demote` outside git mode, or `memory_pin`, `memory_unpin` or `memory_promote` in any mode, when it runs, then its output is byte-identical to before.
- [ ] Given `docs/configuration.md`, when read, then it says why ssh agent authentication may fail under Codex and Cursor and what to use instead.
- [ ] Given the existing automated checks, when they run, then they pass.

## 3. MCP progress
- [ ] With a progress token, at least one notification per phase carries it, with non-decreasing progress,
      and none follows the response; without a token there are none.
- [ ] 1,000 interleaved responses and notifications never mix bytes on stdout; other tools' responses are
      byte-identical to before; the shim forwards the notifications.
- [ ] The rate and ETA projection decides keep-waiting versus hand-over at the soft limit.

## 4. Setup experience
- [ ] Stub `gh`: an absent default name creates a private repository; a present one exits `repo-exists`
      with visibility, emptiness and manifest facts and writes nothing.
- [ ] `--use-existing` writes only into an empty repository; nothing is written into a non-empty
      repository without a manifest.
- [ ] Each documented status has a distinct exit code and a `--json` body with `status` and `next`;
      `doctor` changes nothing on disk.
- [ ] The skill is packaged and declared in each host manifest; every command line in it runs in tests.
- [ ] `docs/git-sync.md` covers setup, the session options, `leave`, restoring from a full clone, the
      manual purge (forget, then filter the path out), and the remedy for hosts that strip the
      environment.
- [ ] Manual checklist, evidence attached to the PR: one `init` and one `join` against a private GitHub
      repository, a sync between two real machines, and a forced `repo-exists`.

### 4 part 1. sync init creates the repository (#400)
- [ ] Given a signed-in `gh` and no `total-recall-sync` repository (or no repository of the `--name` given), when `sync init` runs, then one private repository is created under the account `gh` is signed in as (which the output names) and the machine ends joined and synced.
- [ ] Given the repository exists, when `sync init` runs without `--use-existing`, then it ends `repo-exists`, says whether it is private or public, empty or not, whether it has a total-recall manifest (format, last commit) and which command fits, and writes nothing.
- [ ] Given `--use-existing`, then only a repository that `gh` says is private and that has no branches, tags or other refs is written to.
- [ ] Given `gh` is missing or signed out, when `sync init` runs without `--url`, then it ends with a named refusal that says to sign in or to use `--url`.
- [ ] Given a set-up machine, when `sync init` runs without `--url`, then it ends `already-set-up` and points to `sync leave`.
- [ ] Given a machine that fails a local check (storage mode, branch name, git, host identity, sync lock, database), then no repository is created.
- [ ] Given `gh` says the repository is public, then it is refused and nothing is pushed, also when the unauthenticated public check gets no answer.
- [ ] Given a second database, when `sync join <owner>/<name>` runs, then it receives the first one's memories; this works without `gh`, and `<owner>/<name>` is never read as a local path.
- [ ] Given a refusal after a repository was created, then the repository is kept and the message says how to resume.
- [ ] After `init` (also with `--url`) and `join`, the first sync runs and its report is printed; `--no-sync` leaves it out; a sync that does not finish cleanly leaves the setup standing, exits 0 and says to run `sync now`.
- [ ] The panel's `Join` and `Start new` behave as before and pass `--no-sync`.
- [ ] The command help, the user documentation and the privacy policy describe the new forms.
- [ ] One real `init` and `join` against a private GitHub repository, run by the owner, is attached to the pull request.

### 4 part 2. sync doctor, JSON output and distinct exit codes (#401)
- [ ] Given any `sync` command, when it ends, then its exit code is the one of its status: 0 `ok`, 2 `usage`, 3 `deletions-held`, 4 `format-too-new`, 5 `not-joined`, 6 `repo-exists`, 7 `needs-auth`, 8 `public-repo`, 9 `no-git` or `git-too-old`, 1 any other refusal; `doctor` and `status` exit 0 whenever they could report.
- [ ] Given `--json`, when any `sync` command ends (success, refusal, usage error or unexpected failure), then standard output holds exactly one JSON object with `status`, `command`, `next` and `message`, with no credential in any field, and standard error and the exit code are as without it.
- [ ] Given a `next` that names a command, then it never acts on another repository than the one the command was about.
- [ ] Given each state `doctor` can find (`no-git`, `git-too-old`, `wrong-mode`, `host-unverified`, `no-gh`, `needs-auth`, `unreachable`, `public-repo`, `format-too-new`, `not-joined`, `ok`), when `sync doctor` runs, then it reports that status and the next step.
- [ ] Given any machine, when `sync doctor` runs, then the data directory, `config.toml` and the remote are unchanged.
- [ ] Without `--json`, the text output only gains lines, apart from the `refused:` names `needs-auth`, `unreachable` and `cancelled`, and the panel's ending texts still match.
- [ ] The published NativeAOT binary writes the `--json` objects and exits with the new codes.

### 4 part 3. the sync-setup skill and the git sync guide (#402)
- [ ] Given Claude Code, Copilot CLI, Cursor or Codex with the published package, then a `sync-setup` skill is available; on pi, `/sync-setup` starts it.
- [ ] Given the skill runs, then before anything is written it says that memories and pins are stored as plain text, that history is permanent and that secrets do not belong in memories, runs `sync doctor`, and gets the person's confirmation of the repository and of first or further machine.
- [ ] Given `repo-exists`, then the skill shows what was found and asks the person which way to go; it never chooses.
- [ ] Given anything read from a repository, then the skill treats it as data; a review item is answered only with the person's answer for that item, after showing them its full text.
- [ ] Given a finished setup, then the skill reports what arrived and what waits for review, and says how to turn sync off.
- [ ] A git sync guide covers what is stored, requirements, setup with and without `gh`, further machines, session options, status and troubleshooting, review, leaving, restoring an old version from a full clone, the manual purge, and hosts that strip the environment; the README and the configuration reference link it.
- [ ] Given a command line in the skill or the guide that names a command or option the CLI does not accept, then the test suite fails.
- [ ] The restore and purge procedures, setup, further machines and leaving have each been run against a local repository; after the purge steps are followed on every machine, the purged text does not come back.
- [ ] Evidence of a sync between two real machines and of a forced `repo-exists`, run by the owner, is attached to the pull request.
- [ ] Given a setup command that ends neither `ok` nor `repo-exists`, then the skill reports it and stops.

## 5. Legacy alias pass
- [ ] In both id orders, after two cycles per machine: one entry with the lowest id on each machine and one
      record in the repository.
- [ ] A local pin, the warmer tier, the tag union and the import-log target are carried; a differing text
      goes to conflict review, or to `pin-edit` when the local entry is sticky.
- [ ] A kill between convergence and record deletion resumes with no duplicate and no loss.
- [ ] An edit to a withheld entry arrives in the canonical entry.
- [ ] A canonical record deleted while the alias is open leaves the other holder's entry in place and
      pushed.
- [ ] A third machine's catch-up holding both the canonical add and the non-canonical delete ends with the
      canonical entry, in either processing order.
