Shows what your Paseo agents recall and store with [total-recall](https://github.com/strvmarv/total-recall), and the
state of your memory store.

- **Agent**: which storage the focused agent uses, what needs attention, how full its context is, its tasks, what it
  searched and stored, the size of the store and the tokens used.
- **Work**: the open pull requests and issues of the workspace's github.com repository. A press on one opens Paseo's
  New workspace screen with the prompt filled.
- **Memory**: search, read, add, edit, pin and forget memories, and find near-duplicates.
- **Sync**: the state of total-recall's git sync, `Sync now`, and answers to what it holds for you.

## How it works

The panel reads the focused agent's timeline for its total-recall calls. For the store it runs the total-recall that is
already installed on the machine of the Paseo daemon. It starts no total-recall server and downloads nothing.

## Setup

- total-recall installed on the daemon's machine, and connected to your agents. The plugin shows it; it does not
  connect it.
- Paseo 0.22.4 or newer, with plugins turned on.
- For `Work`: `git`, and [`gh`](https://cli.github.com) signed in, on the daemon's machine.
- Two settings, both empty by default: the total-recall folder to use and the folder with the memory store.
- Checked with Claude agents on Linux. Other agents, macOS and Windows were not tried.

An older total-recall shows less, and the panel says so where it does.

## What it reads, writes and sends

- **Reads**: the focused agent's timeline, at most the last 2,000 entries, and the memory store.
- **Writes**, only when you press the button: `Add`, `Edit`, `Pin`, `Unpin` and `Forget` change the memory store;
  `Sync now` and the answers on `Sync` run total-recall's own sync commands, so your memories go to the git repository
  you set up.
- **GitHub**: only while `Work` is open, your `gh` asks github.com for the repository's open pull requests and issues,
  under your account. This sends the repository's name. Both lists can be turned off in the settings.
- **Sync**: where total-recall is set up with git sync or Cortex, what you change here is synced too, by total-recall
  in the background. With Cortex, a `Knowledge` search on `Memory` sends your words to it.
- **A remote embedding provider**, if you configured one in total-recall: it receives the words you search for, the
  text you add or edit, and the texts `Find duplicates` checks.
- **Your own devices**: memory text shown in the panel travels over Paseo's connection to each device you use it on.

The plugin contacts nothing else itself and writes no memory text to a log. Only the owner of the Paseo host can use
the panel. Like every Paseo plugin it is trusted code that runs on the daemon's machine without a sandbox.

With `postgres` storage there is no pinned list, a memory's text cannot be opened and memories cannot be changed.

More: the [README](https://github.com/strvmarv/total-recall/blob/main/paseo/README.md) and the
[privacy policy](https://github.com/strvmarv/total-recall/blob/main/PRIVACY.md).
