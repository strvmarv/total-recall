# total-recall on OpenCode

## Install

No stop condition. This page is for OpenCode 2 (`opencode --version` prints `2.x`). OpenCode 1 plugins do not run on OpenCode 2; for OpenCode 1, see Known gaps.

On OpenCode 2, total-recall is a plugin. It registers the MCP server itself, so no `opencode.json(c)` entry is needed. It adds the startup instructions to each session, re-asserts pinned directives as the session goes on, and adds the total-recall skills. The install script puts a small loader for it in OpenCode's global plugins folder, `~/.config/opencode/plugins/total-recall/index.js` (or under `$XDG_CONFIG_HOME/opencode`), when that config folder exists and the package is installed under `node_modules` (not from a git checkout). OpenCode loads a plugin folder there in every project.

### Path 1: the plain install (recommended)

**Ask first.** This install runs the package's install script, which may change other tools on the machine: Hermes, Kiro, Cline, Windsurf, Gemini CLI, Zed, VS Code and Copilot CLI's MCP config, and OpenCode's plugins folder. Beyond adding an MCP entry it can switch Hermes's memory provider, add a Gemini CLI hook that runs on every prompt, and add an OpenCode plugin that runs in every OpenCode project (it registers the MCP server and adds text to the model's instructions on every prompt). Tell the user this and get a yes before running it; the user asking you to install total-recall is not that yes. On a no, use the form that skips the install script, given below. The detail is in [What the install script changes](https://raw.githubusercontent.com/strvmarv/total-recall/main/docs/npm-postinstall.md).

```sh
npm install -g @strvmarv/total-recall
```

Then check that `~/.config/opencode/plugins/total-recall/index.js` exists. If it does not (the config folder did not exist yet, say), take step 1 of path 2.

### Path 2: nothing else touched

The form that skips the install script:

```sh
npm install -g --ignore-scripts @strvmarv/total-recall
```

1. **Ask first**: add the package's `opencode` folder to `plugins` in OpenCode's global config, `~/.config/opencode/opencode.json` or `opencode.jsonc` (use the file the user already has, and keep the rest of it, including comments). The folder is `<npm root -g>/@strvmarv/total-recall/opencode`; `npm root -g` prints the first part. Tell the user the plugin runs in every OpenCode project. A configured local plugin must be a folder, not a file:

```jsonc
{
  "plugins": ["/absolute/path/to/node_modules/@strvmarv/total-recall/opencode"]
}
```

On this path the plugin starts the MCP server with `node` from PATH, since no install script recorded which node to use.

If the user's config already has a `total-recall` server under `mcp.servers` (or under `mcp`, the OpenCode 1 form), the plugin leaves it in place and OpenCode uses it; the plugin's floor still runs. If it was written by an earlier version of this page (`"command": ["total-recall"]`), tell the user they can delete it.

## User steps

1. Restart OpenCode, or run `opencode service restart` when it runs as a background service, so it loads the plugin.
2. To turn the plugin off, delete `~/.config/opencode/plugins/total-recall/` (path 1), or remove its `plugins` entry (path 2), or add `"-total-recall"` to `plugins`. A later install writes the loader again on path 1.
3. Uninstalling: `npm uninstall -g @strvmarv/total-recall` leaves the loader in place; delete `~/.config/opencode/plugins/total-recall/`. A loader whose package is gone fails to load and OpenCode logs it; it does not stop OpenCode.

## Verify

Now: `total-recall --version` should print the version that `npm view @strvmarv/total-recall version` reports. Then check for the loader as described under Install.

In the next session, the user pastes the check prompt from `INSTALL.md`, Step 4. In that session, `opencode mcp list` lists `total-recall`, and the model can name the `total-recall` context block in its instructions.

## What you get

- The `total-recall` MCP server, registered by the plugin: `node <package>/bin/start.js`, with `TOTAL_RECALL_HOST=opencode` and the workspace as its working directory, so project-scoped pins and project docs follow the project.
- The startup instructions (`skills/commands/SKILL.md` without its front matter, plus a note on running the CLI), as a session instructions entry under the key `total-recall`, put on the first prompt of each session. OpenCode keeps it across restarts, forks and compaction, and it does not break the prompt cache.
- The pinned-directive floor: on each prompt the plugin runs the engine's `pinned-floor` and, when its throttle re-injects, puts the pinned block under the key `total-recall-floor`. OpenCode announces a changed entry to the model as a system update. As on other hosts, a session's first prompt injects nothing, because `session_start` already returns the pins.
- The skills `total-recall-commands` and `using-total-recall`.
- Updating: run `npm install -g @strvmarv/total-recall` again (add `--ignore-scripts` if you installed that way), then restart OpenCode.

## Known gaps

- **OpenCode 1:** the plugin uses the OpenCode 2 plugin API. On OpenCode 1, add the MCP server by hand under the top-level `mcp` key, `{"total-recall": {"type": "local", "command": ["total-recall"], "enabled": true}}`, and paste the body of [`.kiro/steering/total-recall.md`](https://raw.githubusercontent.com/strvmarv/total-recall/main/.kiro/steering/total-recall.md) into the persistent instructions yourself. That gives the tools and the instructions, with no floor.
- There is no `session_end` hook: as on Claude Code, nothing calls `session_end` after a turn. The model calls it when the instructions say so.
- The floor does not read a hand-configured server's `environment`. With a `TOTAL_RECALL_HOME` or database path set only in a `mcp.servers.total-recall` entry, the floor reads the default store; set those variables in the environment OpenCode starts with instead.
- The floor runs only once the engine is downloaded, which the MCP server does on its first start.
- The plugin text names the `/total-recall:commands` slash command of Claude Code, which OpenCode does not have; a note in the startup text says to run the CLI instead.
- Windows and macOS were not tested; the loader's location follows OpenCode's config folder on Linux.

## Evidence

Observed on OpenCode 2.6.7 (Linux, 2027-01-01) with total-recall 4.33.0's engine, a throwaway OpenCode config folder and store, and `amazon-bedrock/eu.anthropic.claude-haiku-5-5`, run with `opencode run --standalone`:

- The loader in `<config>/plugins/total-recall/index.js` loaded (OpenCode logged `loading plugin`), and `setup` received `ctx.location.directory` set to the project.
- The model saw the `total-recall` context block on the first prompt, listed both skills, found the `total-recall` MCP tools and called `session_start`.
- A memory stored and pinned through the tools came back in a second session: its first prompt injected no floor, and its second prompt showed a `total-recall-floor` block with the pinned text, which the model followed.
- The prompt hook event carries `sessionID`, `messageID`, `prompt`, `metadata` and `delivery`; an entry put inside it reached the model in the reply to that same prompt.

The plugin API is read from the OpenCode 2 docs: [Building plugins](https://opencode.ai/docs/build/plugins/), [Server](https://opencode.ai/docs/build/plugins/server/), [Plugins](https://opencode.ai/docs/plugins/), [MCP servers](https://opencode.ai/docs/mcp-servers/), [Skills](https://opencode.ai/docs/skills/) and [Migrate from V1](https://opencode.ai/docs/migrate-v1/).
