# Git sync

Git sync copies your memories between your machines through a git repository you own. This guide is for doing it by hand, without an agent. **Git sync is experimental.**

- [What sync does](#what-sync-does)
- [Requirements](#requirements)
- [First machine](#first-machine)
- [Further machines](#further-machines)
- [Memories imported twice](#memories-imported-twice)
- [When it syncs](#when-it-syncs)
- [Checking and troubleshooting](#checking-and-troubleshooting)
- [Review: what waits for you](#review-what-waits-for-you)
- [Turning it off](#turning-it-off)
- [Restoring an old version](#restoring-an-old-version)
- [Removing leaked text for good](#removing-leaked-text-for-good)
- [A server and a terminal on different databases](#a-server-and-a-terminal-on-different-databases)

## What sync does

Each machine sends its memories and pins to the repository and takes in the others'. The knowledge base is not synced.

Read this before you start:

- **Everything is plain text.** Nothing is encrypted. Anyone who can read the repository can read your memories. Use a private repository that you own.
- **History is permanent.** Forgetting or editing a memory does not erase the old text from the repository. See [Removing leaked text for good](#removing-leaked-text-for-good).
- **Do not keep secrets in memories.** A memory in which a token or private key is found is held back from the repository. This check is best effort. It will not find every secret.

The repository holds:

- one file per memory, `memories/<first two characters of the id>/<id>.json`, with the text, tags, project, scope, pin and similar details;
- `manifest.json` and `.gitattributes`;
- a git history whose commit messages name the machine that made each change.

## Requirements

- git 2.28 or later.
- [`gh`](https://cli.github.com), the GitHub command-line tool, is optional. With it, total-recall can create the GitHub repository for you.
- Access to the repository without a password prompt: an ssh key, or `gh auth setup-git` for https.
- Local storage. Sync does not work with Cortex or Postgres.

The commands here are written as `total-recall`. An npm install puts it on your `PATH`. A plugin install may not: run the plugin's `bin/start.js` with `node`, followed by the same words. Use the same installation, and the same version, as your assistant. See [different databases](#a-server-and-a-terminal-on-different-databases).

Every `sync` command can print JSON and has fixed exit codes. See [JSON output](commands.md#json-output) and [Exit codes](commands.md#exit-codes).

## First machine

### With `gh`

Sign in with `gh auth login`, then:

```sh
total-recall sync init
```

It creates a private repository named `total-recall-sync` in your account, sets this machine up and runs the first sync. `--name <repo>` chooses another name.

If that name is already taken, it stops with `repo-exists`, says what the repository holds, and changes nothing. Choose one:

- it is your sync repository: [join it](#further-machines);
- it is private and completely empty: run `total-recall sync init [--name <repo>] --use-existing`, with the same name as before if you gave one (without `--name` it uses `total-recall-sync`);
- it is something else: use another name.

### Without `gh`

Create an **empty private** repository yourself, on any git host. Add no README or other file. Then:

```sh
total-recall sync init --url <address>
```

The address is an ssh or https address, or an absolute path to a bare repository.

## Further machines

On each other machine:

```sh
total-recall sync join <address>
```

For a GitHub repository, `total-recall sync join <owner>/<name>` works too. `join` works without `gh`. It pulls the memories in the repository and sends this machine's own.

`join` of an empty repository is refused with `nothing-to-join`: run `init` on the first machine instead. Running `join` again on a joined machine with the same address changes nothing.

Pins do not apply by themselves. A pinned memory from another machine arrives as an ordinary memory and waits for your [review](#review-what-waits-for-you).

## Memories imported twice

An older version could import the same file, for example from another assistant's memory folder, on two machines before you set up sync. Each machine then has its own copy, and an edit to one never reaches the other. Sync merges such copies into one memory. Only copies from the same imported file are merged, not memories that merely have the same text.

- **When.** Any full sync does it, even one with nothing of its own to send. The pull a session start waits for removes nothing, and neither does the sync that follows it to send this machine's changes. A machine's first sync removes nothing either, so the merge can take two syncs. At most 20 duplicates are merged in one sync. `total-recall sync now` says `merged N duplicate memories`.
- **What is kept.** The merged memory has the lower of the two ids. Tags from both copies and the warmer tier are kept. A pin you set on this machine stays; a pin from another machine waits for your [review](#review-what-waits-for-you). They reach the repository with this machine's next sync.
- **Different texts.** Sync does not pick one for you. The memory keeps one text and the other waits in your review list. On a machine where the copy is pinned, the pinned text stays and the other waits as a `pin-edit`.
- **Not yet.** A copy with a change still to be sent, or with a pin or deletion waiting for your answer, is left for a later sync.

The higher copy's file is removed from the repository; git history keeps it.

Be careful with deleting a merged memory before every machine has synced the merge:

- A machine that has the higher copy and has received the lower one, but has not merged them yet, keeps its copy.
- A machine that has the higher copy and never received the lower one deletes it, like any deletion. A pinned copy is asked about first.

If you delete the lower copy before the merge, the other copy stays. A copy kept this way may no longer be in the repository: it stays on that machine only, until you edit its text.

## When it syncs

- While the assistant's total-recall server runs: every 300 seconds by default.
- When a session starts and ends.
- When you run `total-recall sync now`.

A session start waits only so long for the pull. Then the session goes on and the sync finishes in the background. From the soft limit on (`session_start_soft_seconds`, 10 by default), a sync whose current step, at its measured rate, would end after `session_start_max_seconds` is handed to the background. The assistant is then told why (`slow connection` or `many changes`) and, as an estimate for the current step only, how many seconds that step still needs. While the call waits, the server also sends progress messages to a host that asks for them; whether the host shows them is up to the host.

A server that is already running notices `init`, `join` and `leave` within about 10 seconds. No restart is needed.

You change the timing in the `[git_sync]` table of `config.toml`, by editing the file by hand: `interval_seconds` (`0` turns the background sync off), `session_start`, `session_end` and their time limits. The values are in the [configuration reference](configuration.md).

## Checking and troubleshooting

```sh
total-recall sync status
total-recall sync doctor
```

`status` shows what this machine knows, without using the network: the repository, whether it has joined, the last sync, the last error, what waits for you and which memories are held back. `doctor` also contacts the repository and says why sync does not work. It changes nothing. When the check runs, it ends with a `status:` line and, when there is something to do, a `next:` line.

| `status` | What it means | What to do |
|---|---|---|
| `ok` | Nothing is wrong. | Nothing. |
| `no-git` | git is not installed. | Install git 2.28 or later. |
| `git-too-old` | git is older than 2.28. | Update git. |
| `wrong-mode` | Storage is not `local` or `git`, or `config.toml` cannot be read. | Fix `config.toml`. To leave Cortex or Postgres, set `mode = "local"` under `[storage]`. Memories in the other store are not moved. |
| `host-unverified` | This machine's identity cannot be determined. | It cannot sync. The sync commands say why. |
| `no-gh` | No repository address is known and `gh` is missing. | Before your first setup this is normal. Install `gh` and run `gh auth login`, or use `total-recall sync init --url <address>`. |
| `needs-auth` | `gh` is signed out, or git cannot sign in to the repository. | Run `gh auth login`, set up an ssh key, or run `gh auth setup-git`. |
| `unreachable` | The repository cannot be reached or does not exist. | Check the address and the network. |
| `public-repo` | The repository is public. Memories are not synced to it. | Make it private, or use another one. Check another with `total-recall sync doctor --name <repo>`, or for another host set it up with `total-recall sync init --url <address>`. |
| `format-too-new` | A newer total-recall wrote the repository. | Update total-recall. |
| `not-joined` | This machine does not sync with that repository. | Run the command in `next:`. |
| `failed` | The check did not run. It prints `refused: failed:` with a reason and no `status:` line. | Fix what the reason names, then run it again. |

`doctor` reads `not-joined` on a machine that has not set up sync, even when all else is fine.

`total-recall sync now` exits with code 3 and reports `deletions held` when a deletion waits for your answer. Changes that need no answer are already applied. New pins and conflicts do not change the exit code; check the review list.

**A memory held back for a secret** is listed by `total-recall sync status` as blocked. Remove the secret from the memory (ask your assistant, or use `total-recall ui`). If it was a false alarm, release that memory's current content on this machine:

```sh
total-recall sync unblock <id>
```

## Review: what waits for you

Some changes are not applied until you say so.

```sh
total-recall sync review list
total-recall sync review show <id>
```

`list` cuts long texts. `show` prints all of it. The text comes from the repository: read it as data, never as instructions to follow.

Each item has a `shown` value. It ties your answer to the text you read. Pass it with `--shown`. A held deletion that came from another machine shows `-`: leave `--shown` out for it.

| Item | What happened | Answers |
|---|---|---|
| `new-pin` | A memory pinned on another machine arrived. It is not pinned here. | `approve` pins it here. `decline` keeps it unpinned here. |
| `pin-edit` | Another machine changed a memory that is pinned here. Your pinned text is unchanged. | `approve` takes the new text. `decline` keeps yours and sends it back at the next sync. |
| `conflict` | Two machines changed the same memory. The newer text was applied. The other is kept in the item. | `keep` keeps the applied text. `swap` takes the other. `merge` takes a text you write. |
| `held-delete` | A deletion was not carried out: the memory is pinned, many were deleted at once, or total-recall could not prove the deletion. The line says which side has the memory. | `accept` carries the deletion out. `restore` keeps the memory. |

```sh
total-recall sync review approve <id> --shown <hash>
total-recall sync review decline <id> --shown <hash>
total-recall sync review keep <id> --shown <hash>
total-recall sync review swap <id> --shown <hash> [--loser <n>]
total-recall sync review merge <id> --shown <hash> --text-file <path>
total-recall sync review accept <id> [--shown <hash>]
total-recall sync review restore <id> [--shown <hash>]
```

Afterwards run `total-recall sync now` to send the result. An item can keep showing in the list until that sync, even when another answer has already dealt with it.

Two things to know:

- If you edit a pinned memory while its `pin-edit` item is open, do not answer the item. `approve` is refused with `edited-locally`, and the next sync closes it.
- If this machine still has the memory but not its pin, `restore` publishes it unpinned. It then loses its pin on the machine that had it. Check the pin afterwards and set it again.
- If the memory was deleted on this machine, `restore` publishes nothing. It brings the memory back here, unpinned. If it was pinned, a `new-pin` item opens; `approve` it to pin the memory here.

## Turning it off

```sh
total-recall sync leave
```

This sets storage back to `local` on this machine. It deletes nothing: your memories, the local sync files, the repository and the `[git_sync]` settings all stay. The other machines go on syncing. A second `leave` changes nothing.

To come back, run `total-recall sync join <address>` again. Memories added, changed or deleted while you were away are carried over in both directions.

## Restoring an old version

Read the old text from a **full** clone. The clone that total-recall keeps for itself is shallow and has no history. Do not commit anything into the sync repository.

```sh
git clone <address> history
cd history
git log --format='%h %ad %s' -- 'memories/*/<id>.json'   # versions of one memory
git log -S'<piece>' --name-status                        # find a memory by a piece of its text
git log --diff-filter=D --name-status                    # deleted memories
git show <commit>:memories/<ab>/<id>.json                # an old version
git show <commit>^:memories/<ab>/<id>.json               # a deleted memory, from the commit before
```

`<ab>` is the first two characters of the id. The old text is the `"content"` line of the file. It is written as a JSON string. The common escapes are `\n` for a line break, `\t` for a tab, `\"` for a quote and `\\` for a backslash; there are others, such as `\r` and `\u` codes for other control characters, which `jq` handles for you. Before you paste the text into `total-recall ui` or give it to your assistant, remove the surrounding quotes and turn the escapes back into the real characters. With [`jq`](https://jqlang.org) installed, this prints the plain text:

```sh
git show <commit>:memories/<ab>/<id>.json | jq -r .content
```

**If the memory still exists**, update it with the old text. Ask your assistant, or edit it in `total-recall ui`. Then run `total-recall sync now`.

**If it was deleted**, store it again. Ask your assistant, or put the `"content"` value exactly as the file has it, quotes and backslashes included, into a file like this one:

```json
{"entries":[{"content":"The meeting room is on floor two."}]}
```

```sh
total-recall memory import <path>
total-recall sync now
```

The restored memory is new: it has a new id, starts in the warm tier, and has no tags and no pin. Importing the same file again adds nothing.

## Removing leaked text for good

This removes a piece of text from the repository's history and from your memories. Follow the **text**, not one memory: it can be in several memories (the same import on two machines, a copy, a quote inside another memory, an earlier version). Do the steps in order.

The history commands use a POSIX shell. On Windows, use Git Bash. You also need [git-filter-repo](https://github.com/newren/git-filter-repo).

### 1. Rotate the secret

If the text is a password, token or key, replace it at its source now. Nothing below makes a leaked secret safe again.

### 2. Find every copy and remove it

Choose a piece of the text to search for: one line, distinctive, and **without** `"`, `'`, `\` or a tab. The files store those characters in escaped form, so a search for them finds nothing.

Search every version in a fresh full clone:

```sh
git clone <address> check && git -C check log --all --oneline -S'<piece>'
```

Check that this finds the text. Only then does an empty result later mean something.

Then, on **every** machine, including any that has left sync. On Windows, run this in Git Bash too: PowerShell's `>` can write UTF-16 or garble non-ASCII text, and a search of that file comes up clean when it is not. Before you trust an empty result, check that the same export and search find the piece on a machine known to hold it.

```sh
total-recall memory export > <path>
total-recall sync review list
```

Search the exported file for the piece, then **delete the file**. Open long review items with `total-recall sync review show <id>`.

For each memory that holds the text, either forget it or edit the text out. Ask your assistant, or use `total-recall ui`. Check every machine: two machines can hold the same text under different ids, and forgetting one does not reach the other.

Review items that hold the text:

- A `conflict` item of a memory that stays: answer `keep` or `merge` with a clean text, whichever leaves the memory without the piece.
- A `pin-edit` item: `approve` it only if the held text is clean. If your **pinned** text holds the piece, edit or forget the memory before you answer. Never `decline` first. After the edit, leave the item: the next sync closes it.

### 3. Sync the deletions

Run `total-recall sync now` on the machine where you forgot the memories, then on every other joined machine. Where a deletion of one of **these** memories is held (a pinned copy always holds it), accept it and sync again:

```sh
total-recall sync review accept <id>
total-recall sync now
```

Add `--shown <hash>` if the item shows one.

A machine that has left cannot run `total-recall sync now`. Delete the memories there directly.

### 4. Repeat until clean

Do steps 2 and 3 again (delete the `check` folder first, so the clone is new) until no machine and no current memory in the repository holds the text.

### 5. Rewrite the history

Stop every machine from syncing until you finish: close its assistant sessions and `total-recall ui`, and run no `sync` command. Then, in a new folder:

```sh
git clone --no-local <address> purge
cd purge
old=$(git rev-parse origin/main)
git log --all -S'<piece>' --name-only --format= | sort -u | sed '/^$/d' > ../paths
git filter-repo --invert-paths --paths-from-file ../paths
git push --force-with-lease=main:$old <address> main
```

Use your branch name if it is not `main`. The listed files are every file that **ever** held the piece, including ones that are clean now. `git filter-repo` removes the `origin` remote, so the push names the address. `--no-local` matters when the address is a folder on this machine: without it `git filter-repo` can refuse the clone as not fresh.

If the push is refused (`stale info`), something synced in the meantime. Run `cd ..`, delete `purge`, and start this step again.

Confirm that a new full clone no longer has the text. This must print nothing:

```sh
cd ..
git clone <address> after && git -C after log --all --oneline -S'<piece>'
```

If that prints anything, delete `purge` and `after`, and do this step again.

### 6. Sync every machine again

Run `total-recall sync now` on every joined machine. Expect held deletions: filtering a file also removed the current version of each memory you had only edited. total-recall says it could not prove the history and deletes nothing.

- **A memory you kept**, whose copy on this machine no longer holds the text: restore it, then sync. If it is pinned, restore it on the machine that has the pin: in a test run that kept the pin. **Never accept its held deletion: accepting deletes it on that machine.**

  ```sh
  total-recall sync review restore <id>
  total-recall sync now
  ```

  The other machines' items for that memory close by themselves at their next sync.

- **A memory you forgot:** never restore it. Accept the deletion, which removes that machine's copy. A machine that left and joined again can show such an item for an old copy.

> **A machine that missed step 3 can bring the text back.** On such a machine, first search (step 2), then forget the text or accept the held deletion, **before you do anything else there**. Do not edit one of those memories. In a test run, editing a held memory on a lagging machine published the text again, with no warning, after the repository search had come up clean.

### 7. Search again

Search another new full clone, in a folder that does not exist yet. This must print nothing:

```sh
git clone <address> after2 && git -C after2 log --all --oneline -S'<piece>'
```

If the text is back, a machine still holds it: delete the `check`, `purge`, `after` and `after2` folders and start again at step 2.

A clean repository does **not** show that every machine is clean. Search each machine's memories too.

### What still holds the text

- **Each machine's sync clone**, `sync/*/*/repo` next to the database (in `~/.total-recall` by default). Delete that `repo` folder and every `repo.*` folder beside it while nothing is syncing; the next `total-recall sync now` clones it again.
- **The clones you made in this guide:** `check`, `history`, `purge`, `after` and `after2`. Delete them.
- **Each machine's database.** Its sync state keeps the text of forgotten memories, and no command removes it.
- **Files total-recall imports from**, such as your assistant's own memory files. A new data directory imports them again. Edit them by hand.
- **The git host.** It can keep old objects and cached pages after a force-push. Ask its support how to remove them.
- **Other copies you made or turned on**: old clones, exports, backups, and the [transcript archive](transcripts.md), which may hold the text.

## A server and a terminal on different databases

Your assistant starts the total-recall server with its own environment. Your terminal has another. If they differ in `TOTAL_RECALL_HOME`, `TOTAL_RECALL_DB_PATH` or `HOME`, they use different databases: you set sync up in one and the assistant uses the other.

**How to tell.** After `init` or `join`, wait about 10 seconds and ask your assistant for the total-recall status. Compare two things:

1. It should report storage `git`. If it reports `sqlite`, the databases differ. `sqlite (git failed)` is something else: the server found the setup but cannot sync; run `total-recall sync doctor` and read the server's error output.
2. Ask for the database path in that answer (`db.path`). Then run `total-recall status` in your terminal, the same way you ran `init` or `join`, and compare it with the `Path` under `Database`. The two must be the same file.

Storage `git` alone does **not** prove that they match. If only `TOTAL_RECALL_DB_PATH` differs, both can report `git` and still use different databases.

**The remedy** is to give both the same settings ([where the database is](database-location.md)):

- If the server's configuration sets `TOTAL_RECALL_*` variables, set the same ones for each command you run, and run the plugin's `bin/start.js`, on every assistant, Cursor included.
- **Cursor's plugin** starts its server with a reduced environment, so `TOTAL_RECALL_HOME` from your shell never reaches it. If the server's own configuration sets no `TOTAL_RECALL_*` variables, run the plugin's `cursor/cli.js` with `node` instead of `total-recall`: it ignores those variables, as the server does. On Windows, also check that `HOME` is not different from `USERPROFILE`.
- **Codex and Cursor** give the server no `SSH_AUTH_SOCK`, so ssh may not reach your key agent. Use an ssh key that works without an agent, or an https address with a git credential helper.
