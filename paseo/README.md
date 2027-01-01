# total-recall for Paseo

A [Paseo](https://paseo.sh) panel that shows what the focused agent recalls and stores, and the state of your
total-recall memory store, and lists your repository's open pull requests and issues. You can also search, add, edit,
pin and forget memories from it, and run git sync and answer what it holds for you. It starts no total-recall server and downloads nothing.

## What it shows

The panel follows the agent whose chat has focus, and keeps the last one while a file or terminal has focus.

- **Agent**: cards for whether total-recall was found and which storage it uses, what needs attention, how full the
  agent's context is, its tasks, its searches, used results and stored memories, the size of the store and the tokens
  used. The last lines name the data folder and the engine version, so that a wrong store is easy to notice.
- **Work**: the open pull requests and issues of the workspace's github.com repository, up to 50 of each, updated last
  first, with a filter and `Mine` (written by you or assigned to you). It reads only while the tab is open.
  Press a card to start work on it: Paseo's New workspace screen opens with the prompt filled, and for a pull request
  from the same repository with its branch as the base. You check host, isolation and base and press enter; nothing is
  sent for you. The sidebar switches briefly to the plugin's own view and back to Paseo's default one. If the screen
  does not open, press New workspace within a minute.
- **Memory**: what this agent recalled and stored, and every pinned memory. Press a row for the whole text. An open
  memory has `Edit`, `Pin` or `Unpin`, and `Forget` (press it twice). Above the lists are a search of memories and of
  the knowledge base (press enter; knowledge can be read, not changed), `Add` (for this project or everywhere), and
  `Find duplicates`, which lists near-duplicates so that you can forget the spare ones. Each search and change loads
  the model once, so it takes a moment.
- **Sync**: whether [git sync](https://github.com/strvmarv/total-recall/blob/main/docs/configuration.md) works, `Sync now`, and what waits for you: new pins, edits
  of pinned memories, conflicts, held deletions and memories held back. Open a row to read it in full and answer it,
  with the same buttons, second presses and refusals as the
  [Claude Code panel](https://github.com/strvmarv/total-recall/blob/main/docs/panel.md#answering-what-waits). Joining, starting and leaving sync stay in a terminal.
  `Sync now` goes on when the tab is closed.

Above the agent's message box a pill reads `tr`, with `· 3/6 tasks` when the agent has tasks. Press it to open the
panel.

## What it needs

- For `Work`: `git`, and [`gh`](https://cli.github.com) signed in (`gh auth login`), on the daemon's machine.
- Paseo 0.22.4 or newer, with plugins turned on.
- total-recall installed on the machine that runs the Paseo daemon: see [INSTALL.md](https://github.com/strvmarv/total-recall/blob/main/INSTALL.md). `Agent` works
  with any version that has `total-recall panel status`. The pinned list and the text of a memory need a version with
  `panel pins` and `panel show`, and search, changes, `Sync now` and the answers on `Sync` need one with `panel act`;
  the panel says so when yours is older. Changes work on `sqlite`, `git` (the next sync carries them) and `cortex` (queued until a server next syncs),
  not on `postgres`, and not while the configured store could not be opened.

## Install

The plugin is part of total-recall, so run one of these on the daemon's machine.

If total-recall is installed globally with npm, install the plugin from that copy. Nothing is downloaded:

```sh
paseo plugin install "$(npm root -g)/@strvmarv/total-recall/paseo"
```

After updating total-recall, run `paseo plugin reload total-recall`.

Otherwise (for example, total-recall was installed by Claude Code), install it from GitHub:

```sh
paseo plugin install git:strvmarv/total-recall:paseo
```

`paseo plugin update total-recall` takes a newer version.

Then open the Command Center in a workspace and choose `Open total-recall panel`. `paseo plugin remove total-recall`
takes the plugin out again.

From a checkout of the repository, for work on the plugin (remove an installed one first):

```sh
cd paseo && npm install
paseo plugin install "$PWD"
```

After a change to the source, run `paseo plugin reload total-recall`.

A Paseo plugin is trusted code that runs on the daemon's machine without a sandbox.

## Settings

In Paseo's settings, under Plugins. The folders and templates are empty by default, and both lists are on.

- **Install folder**: the total-recall folder to use. Empty means the newest one found: the one behind `total-recall`
  on the daemon's `PATH`, or the one Claude Code installed.
- **Data folder**: the folder with the memory store. Empty means the one total-recall uses by itself.

- **List pull requests**, **List issues**: turn a list of `Work` off.
- **Prompt for an issue**, **Prompt for a pull request**: what a card puts in the message box. Empty means
  `Work on issue #{number}: {url}` and `Review pull request #{number}: {url}`. `{title}` is also understood; it is other
  people's text, so it is left out unless you ask for it.

`~` is understood. A path that is not absolute counts as empty.

## What it reads

- The focused agent's timeline, through Paseo, to find its total-recall calls. At most the last 2,000 entries; the
  panel then says since when it counts.
- The memory store, through `total-recall panel status`, `panel pins` and `panel show`, which open the database
  read-only.
- Searches and changes go through `total-recall panel act`, one run each, with the request on its standard input. It
  never creates or upgrades a database, and refuses one of another total-recall version or embedding model. A search
  from the panel is not recorded and counts as no access.
- `Sync` reads `panel sync` and `panel review`, which only read. `Sync now` and an answer run `sync now`,
  `sync review` or `sync unblock`, as you would type them, and only after `panel act` has said that the database is of
  the engine's version, because these commands would upgrade an older one.

- The open pull requests and issues, through your `gh`, only while `Work` is open. This is the one thing sent to a third
  party: the repository's name, to github.com, under your account. See [PRIVACY.md](https://github.com/strvmarv/total-recall/blob/main/PRIVACY.md).

Apart from that, nothing leaves the daemon's machine except to your own Paseo apps, and no memory text is written to a log. Only the
owner of the Paseo host can use the panel.

## Limits

- Tasks are the focused agent's own, read from its task list in Paseo or from its calls of total-recall's or Claude
  Code's task tools. A subagent's tasks are not shown.
- Calls made by an agent's own subagents are not counted.
- An agent started with another `TOTAL_RECALL_HOME` than the daemon's uses a store this panel does not show.
- With `postgres` storage there is no pinned list, and a memory's text cannot be opened.
- An entry kept only on a remote knowledge base cannot be opened.
- Checked with Claude agents on Linux. Other agents, macOS and Windows were not tried.
