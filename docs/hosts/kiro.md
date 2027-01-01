# total-recall on Kiro

## Install

No stop condition. The install script configures Kiro through `~/.kiro/settings/mcp.json` and `~/.kiro/steering/total-recall.md` (or under `$KIRO_HOME`), only when `KIRO_HOME` is set or `~/.kiro` exists, and the package is installed under `node_modules` (not from a git checkout). It does **not** copy the hooks; those are per workspace (see User steps).

### Path 1: the plain install (recommended)

**Ask first.** This install runs the package's install script, which may change other tools on the machine: Hermes, Kiro, Cline, Windsurf, Gemini CLI, Zed, VS Code and Copilot CLI's MCP config, and OpenCode's plugins folder. Beyond adding an MCP entry it can switch Hermes's memory provider, add a Gemini CLI hook that runs on every prompt, and add an OpenCode plugin that runs in every OpenCode project (it registers the MCP server and adds text to the model's instructions on every prompt). Tell the user this and get a yes before running it; the user asking you to install total-recall is not that yes. On a no, use the form that skips the install script, given below. The detail is in [What the install script changes](https://raw.githubusercontent.com/strvmarv/total-recall/main/docs/npm-postinstall.md).

```sh
npm install -g @strvmarv/total-recall
```

Then check `~/.kiro/settings/mcp.json` for the `total-recall` entry with the read command in Rules in `INSTALL.md`, and check that `~/.kiro/steering/total-recall.md` exists. For anything missing, take the matching step of path 2 (that step only; do not run the skip-form install again).

### Path 2: nothing else touched

The form that skips the install script:

```sh
npm install -g --ignore-scripts @strvmarv/total-recall
```

Then each step below is its own choice for the user; the agent takes the ones the user accepts. The installed package is located with `npm root -g` (the package is `<npm root -g>/@strvmarv/total-recall`; not run).

1. **Ask first**: add the MCP entry to `mcpServers` in `~/.kiro/settings/mcp.json`, creating the file if it is missing. The `env` is part of the shape the install script writes (`TOTAL_RECALL_HOST` tells total-recall the host is Kiro, which has no session-end event, so `session_end` does not wait for git sync). Do not add a `cwd` of `${workspaceFolder}`: Kiro does not expand it here, and the server then fails to start with `spawn total-recall ENOENT`. Kiro starts the server in the workspace folder without one:
```json
{
  "mcpServers": {
    "total-recall": {
      "command": "total-recall",
      "env": { "TOTAL_RECALL_HOST": "kiro" }
    }
  }
}
```
2. **Ask first**: copy `<npm root -g>/@strvmarv/total-recall/.kiro/steering/total-recall.md` whole (with its front matter, which marks it always-included) to `~/.kiro/steering/total-recall.md`, creating the directory if needed.

Add only the items above and keep the rest of the file. On Path 1, and for a fallback step after it, an `npx` entry in the script's own form (`npx --yes @strvmarv/total-recall`, with or without `@<version>`) is accepted; the script adds `env.TOTAL_RECALL_HOST` to such an entry when it is missing and keeps a value already there. Any other `total-recall` entry that is already there, and any existing entry on Path 2 proper (the script did not run), means stop and ask the user. If you added the entry by hand earlier, add the `env` line and delete any `"cwd": "${workspaceFolder}"` line yourself; the script does not change an entry it did not write.

## User steps

1. Start a new Kiro session.
2. Hooks are per workspace and the install script does not copy them (its header comment says so): to get the floor, the retrieval reminder, the `session_start` call and the capture hook in a workspace, copy the package's `.kiro/hooks/` directory into that workspace's `.kiro/hooks/`.

## Verify

Now: `total-recall --version` should print the version that `npm view @strvmarv/total-recall version` reports. A bare `total-recall` on PATH can be an older copy than the one another harness runs. Then the configured check described under Install (the MCP entry and the steering file).

In the next session, the user pastes the check prompt from `INSTALL.md`, Step 4.

## What you get

- The `total-recall` MCP server.
- The startup instructions, as an `always`-inclusion steering file that tells the model to call `session_start`.
- With the workspace hooks copied: the pinned-directive floor (a `UserPromptSubmit` command hook running `pinned-floor --host kiro`, whose plain-text output Kiro appends to context), a `UserPromptSubmit` agent hook that reminds the model to search memory, a `SessionStart` agent hook that calls `session_start`, and a `Stop` agent hook that runs after every turn: it sends `memory_feedback` for the turn's search, captures corrections, preferences and decisions, and calls `session_end`, which runs the fast hot-tier sweep (Kiro has no session-end event) (all from `.kiro/hooks/` and `AGENTS.md`).
- Updating: run `npm install -g @strvmarv/total-recall` again (add `--ignore-scripts` if you installed that way), then restart Kiro.

## Known gaps

- Without the workspace hooks there is no floor and no capture hook; only the steering file's instruction remains.
- The token-growth throttle is inactive for Kiro (the payload lacks `transcript_path`); the floor runs on the turn count only.
- The floor hook runs `total-recall` from PATH, which both install paths provide (`npm install -g`). The plain install's MCP entry is `npx --yes @strvmarv/total-recall@<version>` instead, pinned to the installed version and refreshed by a later install (see [What the install script changes](../npm-postinstall.md#the-npx-entries)); after an update both are the same version, but an older `total-recall` earlier on PATH would serve the floor. The Verify step shows which one PATH finds.
- Kiro has no slash commands. Text that names `/total-recall:commands ...` (the `hot_tier_compaction_suggested` hint, the floor's compaction nudge) does not apply here; the terminal equivalent of a compaction is `total-recall compact --run`, and the steering file tells the model so.

## Evidence

The install steps are read from `scripts/install-kiro-hooks.js`, `.kiro/` and `AGENTS.md`; the install script was not run on Kiro. The header comment of `scripts/install-kiro-hooks.js` states that hooks are not copied.

Observed on Kiro (Windows, total-recall 4.13.0, 2026-12-21), with workspace hooks of the same shape as `.kiro/hooks/`: the `total-recall pinned-floor --host kiro` command hook exits 0 and its plain-text output (the pinned block, or the compaction nudge) reaches the model on the following prompts; the `Stop` agent hook's `memory_feedback` and `session_end` calls run after each turn, and `memory_search`, `kb_search` and `memory_store` keep working in the same session after `session_end`.

Observed on Kiro IDE (Linux, Kiro 1.7.115, total-recall 4.33.0, 2026-12-31): with `"cwd": "${workspaceFolder}"` in `~/.kiro/settings/mcp.json` the server does not start, and the MCP log shows `Failed to connect: spawn total-recall ENOENT`; Node reports a missing working directory that way, and `spawn('total-recall', [], { cwd: '${workspaceFolder}' })` gives the same error. Without a `cwd` the server connects, and its working directory is the open workspace folder.
