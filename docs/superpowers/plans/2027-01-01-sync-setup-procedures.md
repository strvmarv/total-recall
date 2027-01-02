# The git sync guide's procedures, run on local repositories (#402)

Run on 2027-01-01, Linux, git 2.47.3, engine built from this branch (`5368637b`, `dotnet build -c Release`).
This is what was run and seen; the guide takes its procedures from here.

## Set-up and limits

- Four "machines" (A, B, C, D), each with its own scratch `HOME` and `TOTAL_RECALL_HOME`, every engine process
  started with `env -i`, `TOTAL_RECALL_NO_UPDATE_CHECK=1`, from an empty directory, with no `gh` on `PATH`.
  Each store was empty before its first write.
- The repository was a local bare one: a plain path for the purge, `file://` for the other procedures. So the
  public-repository check was skipped, and nothing below was seen against GitHub.
- **Not run:** `sync init` without `--url` (it needs `gh` and GitHub); only its `no-gh` refusal was seen.
- `memory_delete`, `memory_update`, `memory_pin` and `session_start` went through `total-recall serve` over stdio.
- `git_filter_repo.py` came from the `git-filter-repo` 2.47.0 wheel on PyPI (sha256 checked); there is no `pip` here.

## The purge

### The state before it

The searched piece was `quokka-marmalade-seventeen` (one line, no `"`, `'`, `\` or tab).

| Memory | What it covered |
| --- | --- |
| M1 | holds the piece and a quoted phrase (`"blue heron"`); ordinary on B |
| M2 | holds the piece; pinned on B, held as a `new-pin` item on A, C, D |
| M4 | held the piece; edited on A to drop it before the purge |
| M5 | holds the piece; pinned on B; then edited clean on A (B held a `pin-edit` item with clean text) |
| M6 | clean; pinned on B; then edited on A to add the piece (B held a `pin-edit` item with the piece) |
| M7 | edited on C (with the piece) and on A (without): a `conflict` item on A with the piece as the loser |
| O-A, O-B | two memories of one imported origin under different ids |
| M8 | unrelated |

- C joined, synced M7, and then did not sync again until after the rewrite (the lagging machine).
- D joined, synced, and ran `sync leave`. It rejoined after the purge.

**One origin under two ids.** The same `.claude/projects/<project>/memory/gate.md` was put in A's and B's `HOME`.
With the current engine on both, `session_start` gave **the same id** (ids come from the content hash). Different ids
arise from an import made by an older engine, so B imported with `c6c50f99` (just after 4.7.0), then ran the current
engine. `import_log` on both held the same content hash `2870a0bf8be0` with ids `8e7f0dbb-…` (A) and `ecd9b4d4-…` (B).
After B joined, the repository held both records, and `git_sync_alias` on A and B held one `open` row pairing them.
A did not have B's copy, and B did not have A's: forgetting on one machine does not reach the other's id.

### Steps and what was seen

**1. Rotate a leaked secret.** Nothing to run.

**2. Find the text, prove the search finds it, then forget.**

```sh
git clone file:///path/to/remote.git check && git -C check log --all --oneline -S'quokka-marmalade-seventeen'
total-recall memory export --out <file>      # on every machine; search the file, then delete it
total-recall sync review list                # on every machine
```

- The clone listed 6 commits; `memory export` and `review list` showed the piece on all four machines.
- A search for a piece **with a quote** (`"blue heron"`) found **nothing** in the repository or in the export file,
  although the memory held it: records and exports store the quote escaped. This is why the piece must have none.
- On A: `memory_delete` for M1, M2, M6 and O-A. `sync review keep <M7> --shown <hash>` answered the conflict:
  `kept …: the memory keeps its text; the review is closed; nothing is pushed`. A then showed nothing.
- On B: `memory_delete` for O-B (only B had it), `memory_update` of M5 to a clean text. M1, M2 and M6 were left, so
  that steps 2 and 3 were also seen to reach them by sync.
- **Editing the pinned memory before answering:** `sync review approve <M5> --shown <hash>` was then **refused**:
  `refused: edited-locally: the pinned memory was edited here after the edit was held; nothing changed; the next sync
  closes the item`. No answer is needed; the next `sync now` closed it and pushed B's text.
- On D (left): `memory_delete` for M1, M2, M5 and O-A, no sync. Its search then showed nothing.
- M6's `pin-edit` item on B (held text with the piece) was left unanswered.

**3. Sync and accept the held deletions.**

- A, `sync now`: `this machine: 4 deleted` / `pushed …: 4 removed`.
- B, `sync now` (exit 3): `2 deletions held for your answer` / `waiting for you: 1 pins, 2 held deletions` (M2 and M6,
  `cause sticky`, `shown -`).
- B: `sync review accept <M2>` and `<M6>` (no `--shown`): `accepted …: the memory was deleted here`.
- Straight after, `review list` on B **still showed** M6's `pin-edit` item with the piece in it. The next `sync now`
  closed it. Then B's search showed nothing.

**4. Repeat until clean.** A, B and D showed nothing. C was left out on purpose.

**5. Rewrite.** No `serve` process was running and no machine synced, except for one deliberate sync to see the refusal.

```sh
git clone file:///path/to/remote.git purge && cd purge
old=$(git rev-parse origin/main)
git log --all -S'<piece>' --name-only --format= | sort -u | sed '/^$/d' > ../paths
python3 git_filter_repo.py --invert-paths --paths-from-file ../paths    # as `git filter-repo …` when installed
git push --force-with-lease=main:$old file:///path/to/remote.git main
```

- `filter-repo` removes the `origin` remote, so the push names the address.
- The paths were 8 files: every file that **ever** held the piece, including the now clean M4, M5 and M7.
- With a sync from A between the filtering and the push, the push was refused:
  `! [rejected] main -> main (stale info)`. A fresh clone, filtered again, pushed `(forced update)`.
- A fresh clone over `file://` then had 0 commits from `log -S`, and no object in it held the piece.
- The bare repository itself **still held the old objects** until `git gc --prune=now` ran in it. A real host may keep
  them the same way.

**6. Sync every joined machine.**

- A and B each: `3 deletions held for your answer` (M4, M5, M7, `cause unproven`), and
  `the repository's history could not be proven: nothing was deleted`.
- A: `sync review restore <id>` for each of the three (`restored …: the next sync publishes it again`), then
  `sync now`: `pushed …: 3 new`. B's next `sync now` pulled them and its three held items closed by themselves
  (`nothing to review`).
- **Restoring from A, which did not hold the pin, unpinned M5 on B.** The pin must be set again, or the memory restored
  on the machine that has the pin. That was run afterwards, on two new machines with a local bare repository: a memory
  pinned and edited clean on B, synced, its file removed from the history, then on B `sync now` (deletion held,
  `remote`, `unproven`), `sync review restore` and `sync now` (`1 new`). B kept the pin and the repository record had
  `"sticky": true`. A pulled it; A's earlier unanswered `new-pin` item stayed open.
- C (lagging): `pulled: 1 new, 7 updated`, `4 deletions held for your answer` (M1, M2, M6, O-A), `nothing to push`.
  The clean versions of M4, M5 and M7 replaced C's old ones. A second `sync now` published nothing.

**7. Search a fresh full clone again.** Clean, **while C still held the piece** in three memories. A clean repository
does not show that every machine is clean.

### A lagging machine can publish the text again

On C, `memory_update` of M1 (still holding the piece, its deletion held) and `sync now` gave `pushed …: 1 new`, with no
warning; the fresh clone had the piece again. So a held deletion on a lagging machine is not a safe state.

Step 2 onwards was then run again: C forgot M1, M2 and O-A (its search and review items went empty), `sync now`
(`3 deleted`, `pushed …: 1 removed`), A and B synced (neither had pulled the republished record, nothing to answer),
C accepted M6's held deletion, the rewrite was repeated, and C, A and B synced.

### The machine that left, joining again

D had deleted its copies directly. `sync join <address>`: `this machine: 4 deleted`, `pulled: 2 new, 6 updated`,
`1 deletions held for your answer` (its old clean copy of M6), `nothing to push`. Nothing came back. A left machine that
had **not** deleted its copies was not run.

### The result

After D rejoined and everything synced, and again after `session_start` on A and B (which still had the source
`gate.md`; nothing was imported again): a fresh full clone had no commit and no object with the piece, and on A, B, C
and D neither the current memories nor the review items held it. **The purged text did not come back** once every
machine had forgotten it.

### Local copies that remain

Searched in each machine's data directory after the purge:

- **The sync clone** (`<dataDir>/sync/*/*/repo`) keeps the old git objects. Deleting that `repo` folder and running
  `sync now` clones it again; once the bare repository had been pruned, the new clone held none. (With a plain-path
  remote that was not pruned, the re-clone copied the old objects back: a local-remote effect, as git copies all
  objects there.)
- **The database** (`total-recall.db`): `git_sync_entry.base_json` of `forgotten` rows keeps the whole record, text
  included, on every machine; C and D also had it in `_meta` `git_sync_arrivals` (previews). No command removes these.
- **The host's own memory file** (`gate.md` on A and B) still holds the text. A **new data directory** with that file
  imports it again at `session_start` (seen on a fifth, unjoined one). Such a source file has to be edited by hand.

## Setup and a further machine

```sh
total-recall memory import f.json              # two memories, local mode
total-recall sync init --url file://…/setup.git
total-recall sync join file://…/setup.git      # second machine
```

- `sync doctor` before setup (no `gh`): `gh: not found`, `status: no-gh`, `next: install gh and run … or run
  total-recall sync init --url <repository>`, exit 0. With only `--url` in mind this status is expected and harmless.
- `sync init` without `--url`: `refused: no-gh: …`, exit 1.
- `init --url`: `initialised a new sync repository at … (branch main)`, `this machine is set up for git sync
  (storage.mode = "git")`, `this machine: 2 new`, `pushed …: 2 new`. The first sync also says
  `the repository's history could not be proven: nothing was deleted`.
- `join`: `joined the sync repository at … (branch main)`, `pulled: 2 new`. Git's fetch and clone progress also shows.
- Afterwards `sync status` read `join state: joined`, `last error: none`; `sync doctor` read `status: ok`.
  `config.toml` held `[storage] mode = "git"` and `[git_sync] remote`, `branch`.
- The clone over `file://` was shallow (`git rev-parse --is-shallow-repository`: `true`).
- `init --url` on a used repository: `refused: repo-exists: this repository already has a 'main' branch; if it is your
  sync repository, run `sync join` instead` (exit 6). `join` of an empty one: `refused: nothing-to-join: …` (exit 1).
  `join` on an already joined machine with the same address succeeded and changed nothing.

## Leave and return

- `sync leave`: `storage.mode is now "local"`, `your memories, this machine's sync state and the repository are
  untouched; [git_sync] is kept, so `sync join <address>` later restores git mode`. The clone stayed. A second `leave`:
  `this machine is not in git mode; nothing changed`.
- After it, `sync now`: `refused: wrong-mode: … `total-recall sync join <address>` turns it on` (exit 1). `sync status`
  reads `storage mode: local` but still `join state: joined`; `sync doctor` reads `status: not-joined` with the `join`
  command as `next`.
- While away, G deleted R1 and added R3, and F changed R2. `sync join <address>` on G: `this machine: 1 new, 1 deleted`,
  `pulled: 1 updated`, `pushed …: 1 new, 1 removed`, nothing to review. F's next sync matched. Changes made on both
  sides while away were carried over both ways. An edit of one memory on both sides was not run here.

## Restoring an old version

The old text is read from a full clone (the machine's clone is shallow):

```sh
git clone <repository> history && cd history
git log --format='%h %ad %s' -- 'memories/*/<id>.json'      # versions of one memory
git log --all -S'<piece>' --name-status                     # find a memory by its text
git log --diff-filter=D --name-status                       # deleted memories
git show <commit>:memories/<first two of id>/<id>.json      # an old version
git show <commit>^:memories/<first two of id>/<id>.json     # a deleted one: from the commit before
```

The text is the record's `"content"` line, already JSON-escaped.

- **Updated memory:** `memory_update` with the old text (through the agent), then `sync now`: `1 text`; the other
  machine pulled it.
- **Deleted memory:** the smallest import file that worked is one line, and the `"content"` line can be pasted into it:

  ```json
  {"entries":[{"content":"R1 the meeting room is on floor two."}]}
  ```

  `total-recall memory import restore.json`: `imported 1, skipped 0`; run again: `imported 0, skipped 1`. It is a **new
  id**, in the warm tier, with no tags and not pinned. `sync now` pushed `1 new` and the other machine pulled it.
  `"tags":[…]` and `"sticky":true` are accepted (dry run). A bare array is refused (`Export file missing entries
  array`), and an entry without `content` is skipped.

## Where the spec's procedure needed more than it says

None of these let the text come back for a person who forgets it on every machine, but the guide should say them:

1. After editing a pinned memory, do **not** answer its pin edit: `approve` is refused and the next sync closes it.
2. A review item can keep showing the text until the next `sync now` after its held deletion is accepted.
3. Step 7 searches only the repository. A lagging machine passes it while still holding the text, and one edit there
   publishes it again. Step 6 needs: on every machine that missed step 3, search again, and forget the text or accept
   the held deletion before doing anything else with it.
4. `restore` from a machine without the pin drops the pin elsewhere.
5. The database keeps forgotten records' text, and a host's source memory file keeps it; neither is in the spec's list
   of local copies (the file is not sync state at all, and re-imports it into a new data directory).
