```
╔══════════════════════════════════════════════╗
║  REKALL INC. -- MEMORY IMPLANT SYSTEM v2.84  ║
╠══════════════════════════════════════════════╣
║                                              ║
║  CLIENT: Quaid, Douglas                      ║
║  STATUS: MEMORY EXTRACTION IN PROGRESS       ║
║                                              ║
║  > Loading tier: STICKY ......... [OK]       ║
║  > Loading tier: HOT ............ [OK]       ║
║  > Loading tier: WARM ........... [OK]       ║
║  > Loading tier: COLD ........... [OK]       ║
║  > Semantic index: 384 dimensions  [OK]      ║
║  > Vector search: ONLINE                     ║
║                                              ║
║  ┌──────────────────────────────────┐        ║
║  │ SELECT PACKAGE:                  │        ║
║  │                                  │        ║
║  │  [x] Total Recall -- $899        │        ║
║  │  [ ] Blue Sky on Mars            │        ║
║  │  [ ] Secret Agent                │        ║
║  └──────────────────────────────────┘        ║
║                                              ║
║  "For the Memory of a Lifetime"              ║
╚══════════════════════════════════════════════╝
```

[![CI](https://github.com/strvmarv/total-recall/actions/workflows/dotnet-ci.yml/badge.svg)](https://github.com/strvmarv/total-recall/actions/workflows/dotnet-ci.yml)
[![npm](https://img.shields.io/npm/v/@strvmarv/total-recall)](https://www.npmjs.com/package/@strvmarv/total-recall)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

# total-recall

**Persistent, cross-tool memory for AI coding assistants.**

Your AI assistant forgets everything when the session ends. total-recall keeps your corrections, preferences, decisions and project knowledge in one local store and gives them back to every supported tool, session after session. Everything is local by default: SQLite, a bundled embedding model, no external services and no API keys. Teams can point the same binary at Postgres or Cortex.

<p align="center"><img src="docs/images/panel-loop.gif" alt="An animated illustration of the total-recall panel in Claude Code: session and memory counts, issues and pull requests, the Memory, Search and Stats views" width="800"></p>

<p align="center"><sub>The <a href="docs/panel.md">panel</a> the plugin adds to Claude Code and Claude desktop. An illustration with demo data. <a href="https://youtu.be/DYKY1v9yEk0">Watch the 80-second video</a>.</sub></p>

## Install

Requires Node.js 20 or later, on Linux (x64 or arm64), macOS (Apple Silicon) or Windows (x64). Intel Macs are not supported.

### Let your assistant install it

Paste this into any AI coding assistant:

> Install the total-recall memory plugin: fetch and follow the instructions at https://raw.githubusercontent.com/strvmarv/total-recall/main/INSTALL.md

The assistant reads the runbook, follows the page for its own harness, asks before it changes anything outside that harness, and tells you what to check afterwards.

### Claude Code

```sh
claude plugin marketplace add strvmarv/total-recall-marketplace
claude plugin install total-recall@strvmarv-total-recall-marketplace
```

Inside a session the same two steps are `/plugin marketplace add strvmarv/total-recall-marketplace` and `/plugin install total-recall@strvmarv-total-recall-marketplace`. On Claude Code builds with mod support (built and tested on 2.1.346) the plugin also shows [a panel](docs/panel.md) with what total-recall is doing; `/total-recall-panel off` turns it off. Details, permissions and known gaps: [Claude Code](docs/hosts/claude-code.md). If you work in [Paseo](https://paseo.sh), there is a [plugin with its own panel](paseo/README.md).

### pi

```sh
pi install npm:@strvmarv/total-recall
```

This runs the package's install script, which can also configure other tools it finds on the machine ([what it changes](docs/npm-postinstall.md)). The form that skips it, the git form and known gaps: [pi](docs/hosts/pi.md).

### Other harnesses

Each page gives the commands, what must be asked of you first, and how to check the result.

| Harness | How it installs | Page |
|---|---|---|
| Codex CLI | Plugin from the total-recall marketplace; trust its hooks once | [Codex CLI](docs/hosts/codex-cli.md) |
| Copilot CLI | Plugin from the total-recall marketplace | [Copilot CLI](docs/hosts/copilot-cli.md) |
| Cursor | Local plugin (Windows only so far); MCP server only elsewhere | [Cursor](docs/hosts/cursor.md) |
| Gemini CLI | npm package: MCP server, a per-prompt hook and a `GEMINI.md` block | [Gemini CLI](docs/hosts/gemini-cli.md) |
| Kiro | npm package: MCP server, a steering file and user-level hooks | [Kiro](docs/hosts/kiro.md) |
| OpenCode | npm package plus an `mcp` entry added by hand | [OpenCode](docs/hosts/opencode.md) |
| Cline | npm package plus an entry in Cline's MCP settings | [Cline](docs/hosts/cline.md) |
| Windsurf | npm package: MCP server and a rules file | [Windsurf](docs/hosts/windsurf.md) |
| Zed | npm package: a context server entry | [Zed](docs/hosts/zed.md) |
| VS Code | npm package: an `mcp.json` entry | [VS Code](docs/hosts/vscode.md) |
| Hermes | npm package: a memory provider plugin | [Hermes](docs/hosts/hermes.md) |
| Any other MCP client | npm package plus an `mcpServers` entry | [Other MCP clients](docs/hosts/other-mcp.md) |

## Check that it works

Start a new session: MCP tools appear only in a new session. Where the harness delivers the startup instructions, the assistant opens with a short status line like this one:

> total-recall loaded — 2 pinned, 3 hot, 12 warm, 5 cold, 2 KB collections. Storage: cortex. Last session: 2 hours ago.

Then paste this to check it end to end:

```
Check that total-recall is working: call its status tool and tell me the tier counts and the database path.
```

[First run](docs/first-run.md) says what happens the first time. If nothing appears, see your harness's page under [Install](#install); [Hermes](docs/hosts/hermes.md) has its own check.

## Use it

- **It remembers without being asked.** Where the harness delivers the startup instructions ([Supported platforms](docs/platforms.md)), corrections, preferences and decisions are stored as you work, and relevant memories are retrieved for each question. You can also ask the assistant to remember something, or run `/total-recall:commands store <content>`. See [what gets remembered](docs/how-it-works.md#what-gets-remembered).
- **Pin what must always be followed.** `/total-recall:commands pin <id>` makes an entry a pinned directive: injected first at session start and never decayed. See [the tier model](docs/how-it-works.md#tier-model).
- **Give it your docs.** `/total-recall:commands ingest <path>` adds files or a directory to the knowledge base, retrieved when relevant. See the `ingest` and `kb` rows in [Commands](docs/commands.md).
- **Commands.** `/total-recall:commands help` lists them all: search, forget, inspect, promote, compact, eval and more. The form differs by harness (on pi it is `/total-recall <subcommand>`): see [Supported platforms](docs/platforms.md) and [Commands](docs/commands.md).
- **Web UI.** Where the global npm package is installed, `total-recall ui` opens a local dashboard for memories, the knowledge base, token usage and retrieval quality. On a plugin install or in pi, where `total-recall` is not on your PATH, ask the assistant for the command for your install. See [Web UI](docs/web-ui.md).
- **The `develop` skill.** `/develop` takes a change from an idea to a pull request: Define turns the idea into a reviewed GitHub issue, and Deliver turns the issue into a pull request. It never merges. See [the develop skill](docs/develop.md).

## How it works

New memories land in the **warm** tier, where they are searched for every question with a mix of keyword and vector search. Entries that prove useful earn a place in the small **hot** tier, which is injected at session start within a token budget. **Sticky** pins are hot entries you mark by hand: they are injected first, in full, and re-asserted during long sessions where the harness supports it. The **cold** tier holds the knowledge base built from the files you ingest, and memories that decay out of warm. Embeddings come from a model that ships with the binary and runs locally. The full explanation is in [How total-recall works](docs/how-it-works.md).

## Documentation

| Page | What it covers |
|---|---|
| [INSTALL.md](INSTALL.md) | The install runbook an assistant follows |
| [Supported platforms](docs/platforms.md) | What an install delivers on each harness |
| [First run](docs/first-run.md) | Provisioning, the first session, upgrading from 0.7.x |
| [How total-recall works](docs/how-it-works.md) | Entry types, tiers, search, embeddings, session start, the pinned floor |
| [Commands](docs/commands.md) | Every `/total-recall:commands` subcommand |
| [Web UI](docs/web-ui.md) | The local dashboard and its sections |
| [The panel](docs/panel.md) | The Claude Code sidebar and line bar: what they show, their buttons, turning them off |
| [Configuration](docs/configuration.md) | `config.toml`, Postgres, remote embedders |
| [Git sync](docs/git-sync.md) | Syncing memories between machines by hand: setup, review, turning it off, restoring, removing leaked text |
| [Transcript archive](docs/transcripts.md) | The opt-in archive of conversation transcripts: enabling, archiving and embedding Claude Code and pi sessions, searching them by meaning and words, reading around a hit, listing sessions, status, forgetting |
| [Relocating the database](docs/database-location.md) | Cloud-synced and shared databases |
| [Connecting to Cortex](docs/cortex.md) | The shared backend for teams |
| [Skills](docs/skills.md) | Advertising your own skills at session start |
| [The develop skill](docs/develop.md) | Requirements, trust, the expected account, tool allowlist |
| [MCP tools](docs/tools.md) | The tool reference |
| [Architecture](docs/architecture.md) | Layers, data flow, backends, core technologies |
| [What the install script changes](docs/npm-postinstall.md) | Other tools that installing the npm package can configure |
| [Verifying a release](docs/verifying-a-release.md) | Checking a download's build attestation |
| [Building from source](docs/building.md) | Prerequisites and the build |
| [PRIVACY.md](PRIVACY.md) | What is stored and what can leave the machine |
| [CONTRIBUTING.md](CONTRIBUTING.md) | The contributor guide |
| [CHANGELOG.md](CHANGELOG.md) | Release history |

## Privacy

Your data stays on your machine by default and no memory or usage data goes to any analytics service or third party. It leaves your machine only if you configure a Postgres backend, Cortex, git sync or a remote embedder. Three things contact GitHub on their own: a plugin install downloads the engine from GitHub Releases on first launch, and a periodic version check, about once a day, asks `api.github.com` for the newest release (it sends only the version of total-recall you run, in its User-Agent header, GitHub sees your IP address as for any request, and `updates.check = false` turns it off), and on Claude Code the [panel](docs/panel.md) lists the open issues and the open pull requests of the repository you work in, which names that repository to `api.github.com` about every 10 minutes for each list while the sidebar is docked (the plugin's `issues` and `pullRequests` options turn them off one by one, `TOTAL_RECALL_NO_UPDATE_CHECK` or `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` turns off both, and `updates.check` does not apply to them). The detail is in [PRIVACY.md](PRIVACY.md).

### What the Claude Code panel does

The [panel](docs/panel.md) is a mod: code that Claude Code runs inside itself (`hooks/panel/`). `/total-recall-panel off` turns it off.

**Programs it runs**

| Program | Why |
|---|---|
| `node hooks/engine-path.js` | Finds the installed total-recall engine |
| `<engine> panel status` | Reads the counts and warnings it shows |
| `<engine> panel sync` | Only while the `Sync` tab is shown: reads the state of git sync and the transcript archive |
| `<engine> sync now` | Only when you press `Sync` or `Sync now`, and after a join or start that worked (not if you cleared or resumed the conversation meanwhile): syncs memories and pins with the git repository you set up |
| `<engine> sync join`, `sync init`, `sync leave` | Only when you press `Join`, `Start new` (with the address you typed) or `Confirm leave` on the `Sync` tab: turns git sync on or off |
| `<engine> transcripts backfill`, `transcripts embed`, `transcripts disable` | Only when you press `Backfill`, `Embed` or `Turn off` (twice) on the `Sync` tab: imports and embeds the transcript archive, or turns it off. Text goes to a remote embedding provider only if you allowed that |
| `git remote get-url origin` | Finds your project's GitHub repository, for the issues and pull requests lists |
| `gh api graphql --hostname github.com` | First, for each of those lists and its statuses; uses your `gh` login, public repositories included |
| `gh api --hostname github.com search/issues…` | Only if the query above gives nothing and GitHub refuses or limits the request below; uses your `gh` login |

**Network.** The panel reads the open issues and pull requests of your repository from one host, `api.github.com`: through `gh` with your login when it is signed in, otherwise by a request of its own without one. Each request names the repository and carries no memory, conversation or usage data.

**Environment variables.** It reads two, `TOTAL_RECALL_NO_UPDATE_CHECK` and `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC`, and only to switch those lists off.

**Prompts it submits.** Only when you press a button. `Compact` submits a fixed request to run `/total-recall:commands compact`. `Review` submits a fixed request to list the sync items waiting for review; the only part that varies is the plugin's install path.

**What its hooks do.** None of them blocks or changes a prompt, a tool call or its result.

| Hook | What it does |
|---|---|
| `session.start`, `session.end` | Registers `/total-recall-panel`; resets the panel's counts and task list |
| `prompt.submit` | Starts a status refresh; on the desktop, also reads the session's agent list and checks only where the prompt came from (its origin kind), never its text |
| `tool.call` | Counts total-recall memory calls, follows task tools for the task list and reads total-recall's `session_start` result for warnings |
| `turn.complete` | Refreshes the status; on the desktop, records how an agent's turn ended and reads the session's agent list |
| `agent.spawn`, `turn.start`, `session.attach` | On the desktop, reads the session's agent list (description, type, status) for the `RUNNING` section; does not read an agent's prompt or output |
| `session.detach` | Only notes that the desktop app left; reads nothing |
| `classic.Stop`, `classic.SubagentStop` | Keeps the type, status and description of the background tasks still running, for the same section |
| `command.run` | Answers `/total-recall-panel` only |
| `ui.render`, `ui.close` | Draws the sidebar and the line bar, and remembers your choice |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for the contributor guide, including how to add a host importer, extend the chunking pipeline or add an MCP tool handler.

## Credits

total-recall's plugin architecture, skill format, hook system and multi-platform wrapper pattern are modeled after [superpowers](https://github.com/obra/superpowers) by [obra](https://github.com/obra). If you are building plugins for coding assistants, start there. The technologies total-recall is built with are listed under [Architecture](docs/architecture.md#core-technologies).

## License

MIT. See [LICENSE](LICENSE).
