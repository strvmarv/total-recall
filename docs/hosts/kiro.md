# total-recall on Kiro

## Install

No stop condition. The install script configures Kiro through `~/.kiro/settings/mcp.json`, `~/.kiro/steering/total-recall.md` and the four `~/.kiro/hooks/total-recall-*.json` files (or under `$KIRO_HOME`), only when `KIRO_HOME` is set or `~/.kiro` exists, and the package is installed under `node_modules` (not from a git checkout). Kiro loads hooks from `~/.kiro/hooks/` in every workspace, so nothing is copied per workspace. With the `total-recall` entry disabled, or an `mcp.json` that cannot be read as JSON, the script installs only the floor hook: the other three ask the model to call the server's tools. Fix the entry and install again to get them. With `TOTAL_RECALL_HOME`, `TOTAL_RECALL_DB_PATH`, `TOTAL_RECALL_USER_ID`, `HOME` or `USERPROFILE` in the entry's `env`, it does not install the floor hook, which would not see them and could show pins from another store.

### Path 1: the plain install (recommended)

**Ask first.** This install runs the package's install script, which may change other tools on the machine: Hermes, Kiro, Cline, Windsurf, Gemini CLI, Zed, VS Code and Copilot CLI's MCP config. Beyond adding an MCP entry it can switch Hermes's memory provider, add a Gemini CLI hook that runs on every prompt, and add four Kiro hooks that run in every Kiro workspace (three of them ask the model to act, on every prompt, after every turn and at session start, which uses model turns). Tell the user this and get a yes before running it; the user asking you to install total-recall is not that yes. On a no, use the form that skips the install script, given below. The detail is in [What the install script changes](https://raw.githubusercontent.com/strvmarv/total-recall/main/docs/npm-postinstall.md).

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
3. **Ask first**: copy the files in `<npm root -g>/@strvmarv/total-recall/kiro/hooks/` to `~/.kiro/hooks/`, creating the directory if needed. Copy the three agent hooks (`total-recall-retrieve.json`, `total-recall-session-start.json`, `total-recall-capture.json`) only when `~/.kiro/settings/mcp.json` is readable JSON with a `total-recall` entry that is not disabled. Copy `total-recall-pinned-floor.json` only when that entry's `env` sets none of `TOTAL_RECALL_HOME`, `TOTAL_RECALL_DB_PATH`, `TOTAL_RECALL_USER_ID`, `HOME` or `USERPROFILE`. If `~/.kiro/hooks/total-recall-prompt-submit.json` exists (an older copy that held two hooks), rename it to `total-recall-prompt-submit.json.bak` (or a `.bak.1` name if that exists), or each prompt hook runs twice; a hook that was turned off in it gets `"enabled": false` in its new file. Tell the user that these hooks run in every Kiro workspace, two on every prompt, one after every turn and one at session start, and that the three agent hooks among them use model turns.

Add only the items above and keep the rest of the file. On Path 1, and for a fallback step after it, an `npx` entry in the script's own form (`npx --yes @strvmarv/total-recall`, with or without `@<version>`) is accepted; the script adds `env.TOTAL_RECALL_HOST` to such an entry when it is missing and keeps a value already there. Any other `total-recall` entry that is already there, and any existing entry on Path 2 proper (the script did not run), means stop and ask the user. If you added the entry by hand earlier, add the `env` line and delete any `"cwd": "${workspaceFolder}"` line yourself; the script does not change an entry it did not write.

## User steps

1. Start a new Kiro session.
2. To turn one hook off, set `"enabled": false` on the hook in its file in `~/.kiro/hooks/`; each file holds one hook, and a later install keeps it off. A deleted file comes back with the next install.
3. A hook that is in both `~/.kiro/hooks/` and a workspace's `.kiro/hooks/` (the older instructions said to copy them there) runs twice; delete that workspace copy. Keep a workspace copy of a hook that is not in `~/.kiro/hooks/`. The install script prints this reminder.
4. Uninstalling: `npm uninstall -g @strvmarv/total-recall` leaves the Kiro files in place. Delete `total-recall-pinned-floor.json`, `total-recall-retrieve.json`, `total-recall-session-start.json` and `total-recall-capture.json` from `~/.kiro/hooks/`, then `~/.kiro/steering/total-recall.md` and the `total-recall` entry in `~/.kiro/settings/mcp.json`. The floor hook exits 0 when `total-recall` is not found, so a leftover hook file does not block prompts, but the agent hooks still ask the model to call tools that are gone. Keep or delete any `total-recall-prompt-submit.json.bak*` file; it may hold your own edits.

## Verify

Now: `total-recall --version` should print the version that `npm view @strvmarv/total-recall version` reports. A bare `total-recall` on PATH can be an older copy than the one another harness runs. Then the configured check described under Install (the MCP entry, the steering file and the four hook files).

In the next session, the user pastes the check prompt from `INSTALL.md`, Step 4.

## What you get

- The `total-recall` MCP server.
- The startup instructions, as an `always`-inclusion steering file that tells the model to call `session_start`.
- Four hooks in `~/.kiro/hooks/`, one per file, active in every workspace: the pinned-directive floor (`total-recall-pinned-floor.json`) (a `UserPromptSubmit` command hook running `pinned-floor --host kiro`, whose plain-text output Kiro appends to context), a `UserPromptSubmit` agent hook that reminds the model to search memory (`total-recall-retrieve.json`), a `SessionStart` agent hook that calls `session_start` (`total-recall-session-start.json`), and a `Stop` agent hook (`total-recall-capture.json`) that runs after every turn: it sends `memory_feedback` for the turn's search, captures corrections, preferences and decisions, and calls `session_end`, which runs the fast hot-tier sweep (Kiro has no session-end event) (all from `kiro/hooks/` and `AGENTS.md`).
- Updating: run `npm install -g @strvmarv/total-recall` again (add `--ignore-scripts` if you installed that way), then restart Kiro.

## Known gaps

- Without the hooks (Path 2 without step 3, or the files deleted) there is no floor and no capture hook; only the steering file's instruction remains.
- The floor hook does not get the MCP entry's `env`. For an entry that chooses its store there, the install script leaves the floor hook out; one installed earlier still runs and reads the default store, so delete it or turn it off. To have the floor with another store, set those variables in the environment Kiro starts with instead of in the entry.
- The floor hook command ends in `|| exit 0`: Kiro blocks the prompt when a Prompt Submit command hook exits non-zero, and without `total-recall` on PATH the shell would exit 127. So a missing command shows no floor and no error.
- The token-growth throttle is inactive for Kiro (the payload lacks `transcript_path`); the floor runs on the turn count only.
- The floor hook runs `total-recall` from PATH, which both install paths provide (`npm install -g`). The plain install's MCP entry is `npx --yes @strvmarv/total-recall@<version>` instead, pinned to the installed version and refreshed by a later install (see [What the install script changes](../npm-postinstall.md#the-npx-entries)); after an update both are the same version, but an older `total-recall` earlier on PATH would serve the floor. The Verify step shows which one PATH finds.
- Kiro has no slash commands. Text that names `/total-recall:commands ...` (the `hot_tier_compaction_suggested` hint, the floor's compaction nudge) does not apply here; the terminal equivalent of a compaction is `total-recall compact --run`, and the steering file tells the model so.

## Evidence

The install steps are read from `scripts/install-kiro-hooks.js`, `.kiro/`, `kiro/hooks/` and `AGENTS.md`; the install script was not run on Kiro.

Observed on Kiro (Windows, total-recall 4.13.0, 2026-12-21), with workspace hooks of the same shape as `kiro/hooks/`: the `total-recall pinned-floor --host kiro` command hook exits 0 and its plain-text output (the pinned block, or the compaction nudge) reaches the model on the following prompts; the `Stop` agent hook's `memory_feedback` and `session_end` calls run after each turn, and `memory_search`, `kb_search` and `memory_store` keep working in the same session after `session_end`.

Observed on Kiro IDE (Linux, Kiro 1.7.115, total-recall 4.33.0, 2026-12-31): with `"cwd": "${workspaceFolder}"` in `~/.kiro/settings/mcp.json` the server does not start, and the MCP log shows `Failed to connect: spawn total-recall ENOENT`; Node reports a missing working directory that way, and `spawn('total-recall', [], { cwd: '${workspaceFolder}' })` gives the same error. Without a `cwd` the server connects, and its working directory is the open workspace folder. Hooks in `~/.kiro/hooks/` run in every workspace; a workspace with its own copy in `.kiro/hooks/` runs each hook twice.
