# sync-setup skill and git sync guide Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** A `sync-setup` skill and `docs/git-sync.md`, with every `total-recall` command line in both tested against the CLI (#402).

**Architecture:** The sync commands' argument parsing becomes callable without executing; a .NET test extracts the command lines from the two Markdown files and feeds them to it. The guide's procedures are first run on local repositories. pi gets a `/sync-setup` command like `/develop`.

**Tech Stack:** .NET 10 (C#, xunit), zero-dependency Node ESM, Markdown.

**Spec:** `docs/superpowers/specs/2027-01-01-sync-setup-skill-guide-design.md`. It is read-only; the skill's and guide's content is specified there and is not repeated here.

## Global Constraints

- No change in what any `sync` command does or prints; the only CLI change is the parse seam.
- No change to the engine, panel, Paseo plugin, MCP tools or host manifests.
- No F# format strings under `src/`.
- Tests use no network and no real GitHub; a test that starts git carries the gating attributes.
- Commits carry no co-author or AI trailer.
- The spec's "Deviation from the parent design" is None: stay inside Part 3 of #398.

## Review Focus

- A fenced command continued with `\`, or followed by a `# comment` or a pipe: it is still checked, not skipped.
- A command indented inside a numbered list's fence, or in a `~~~` fence: still extracted.
- A typo in the verb (`sync joni`) or `sync` with no verb fails the test.
- A placeholder the list does not know fails, rather than being passed through as a literal value.
- The skill run from an install path that contains spaces: the engine path is quoted.

---

### Task 1: Run the procedures on local repositories

**Files:**
- Create: `docs/superpowers/plans/2027-01-01-sync-setup-procedures.md` (what was run and observed; it is the source for the guide)

**Interfaces:**
- Produces: for each procedure, the exact commands, the observed output lines the guide may rely on, and the surviving local copies.

- [ ] **Step 1: Build the engine in the worktree** (`npm ci --ignore-scripts`, `sh scripts/fetch-bge-small.sh`, `dotnet build src/TotalRecall.Host -c Release`).
- [ ] **Step 2: Set up two "machines"** under the run's scratch directory, and one local bare repository. **Every engine process (CLI, MCP server, web UI) runs with `env -i`-style isolation:** `HOME` is a per-machine scratch directory, `TOTAL_RECALL_HOME` is inside it, `TOTAL_RECALL_NO_UPDATE_CHECK=1`, and `TOTAL_RECALL_DB_PATH`, `CLAUDE_CONFIG_DIR`, `XDG_*`, `PI_CODING_AGENT_*`, `CODEX_HOME` and `HERMES_HOME` are unset, so no importer can read the person's own files. `dotnet build` and `npm ci` keep the real `HOME`. Each engine process is started from an empty per-machine scratch directory, never from the worktree, whose docs would be auto-ingested. Before the first write, check that the machine's `status` shows an empty store. `sync init --url` on the first, `sync join` on the second. Memories go in with `memory import`; delete, update and pin go through the engine's MCP server over stdio or the web UI.
- [ ] **Step 3: Run the purge first** (spec, guide section 10, all seven steps), with every case the spec's delivery-run paragraph names: ordinary and pinned copy, a lagging machine, a machine that left and later joins, two memories of one origin under different ids (seed an identical `.claude/projects/<project>/memory/<file>.md` in each machine's scratch `HOME` and call `session_start` there, so the host importer records the origin; `memory import` records none. The record confirms the `import_log` rows), a memory edited to drop the text, a text with a quote, an edit of a pinned memory. If `git filter-repo` is absent (there is no `pip` here), make `python3 -m venv --without-pip` in the scratch directory and fetch the single file `git_filter_repo.py` from a pinned release tag of `newren/git-filter-repo` into it; if that fails, report BLOCKED.
  Expected: after the steps, no revision of a fresh full clone and no machine's current memories contain the fragment.
  **If the purged text comes back, stop and report BLOCKED with the sequence: the owner decides.**
- [ ] **Step 4: Run setup, further machine, leave and return, and restore** (an updated memory and a deleted one, including the smallest `memory import` file that works).
- [ ] **Step 5: Write the record and commit** (`docs(sync): record the guide's procedures run on local repositories (#402)`).

### Task 2: Check command lines without running them

**Files:**
- Modify: `src/TotalRecall.Cli/Commands/Sync/` (`SyncCommandBase.cs`, `DoctorCommand.cs`, `NowCommand.cs`, `ReviewCommand.cs`)
- Create: `tests/TotalRecall.Cli.Tests/Docs/DocCommandLines.cs` (extraction and checking), `tests/TotalRecall.Cli.Tests/Docs/DocCommandLinesTests.cs`

**Interfaces:**
- Produces: `internal interface ISyncArgumentCheck { bool Accepts(string[] args); }`, implemented by all eight sync commands; `static IReadOnlyList<string> DocCommandLines.Problems(string markdown, IReadOnlySet<string> allowedEnginePathLines)` (empty when all good) and `static int DocCommandLines.Count(string markdown)`.

- [ ] **Step 1: Write the failing tests** on inline Markdown strings:
  - accepted: `sync init --url <address>`, `sync join <owner>/<name> --no-sync`, `sync review merge <id> --shown <hash> --text-file <path>`, `sync review accept-deletions --all`, `sync doctor --name <repo> --json`, `memory import <path>`, `status`, `ui`, `memory export > <path>`, a span `sync ...` (a literal ellipsis);
  - rejected: `sync joni <address>`, `sync`, `sync join`, `sync init --uri <address>`, `sync init --url <address> --name <repo>`, `sync review approve <id>`, `memory import <path> --force`, `nosuchcommand`, `memory export --out <path>`, a bare inline span `sync doctor` (a command written without `total-recall` is "another shape"), `sync join <whatever>` (unknown placeholder);
  - extraction: backtick and `~~~` fences, a fence inside a list item, `\` continuation, trailing `# comment`, a pipe, a `>` redirect (both stripped), inline spans; `[git_sync]`, `total-recall-sync` and `git clone …/total-recall-sync` are not matches; `node x/start.js sync now` is a problem unless allowed;
  - no file, network or process: `Accepts` for `review merge … --text-file /does/not/exist` is true.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Cli.Tests --filter DocCommandLines`. Expected: FAIL (types missing).
- [ ] **Step 3: Implement.** Each command's `RunAsync` and `Accepts` go through one parse method, so they cannot differ; `ReviewCommand` splits parsing from running for every verb (the terminal check for `--all` stays a run-time rule that a test instance satisfies through its injected `isTerminal`). `Accepts` drops `--json` as `SyncOutput.RunAsync` does. Commands outside `sync` are looked up in `CliApp.GetRegistryForTestsInternal()` (group and name) and take placeholder arguments only; `ui` is the one named exception. A span that is exactly `total-recall sync ...` or `sync ...` is the skill's naming of the family and is skipped. A command that takes arguments is always written with its placeholders. Placeholders: `<address>`, `<owner>/<name>`, `<repo>`, `<name>`, `<id>`, `<hash>`, `<n>`, `<path>`, each with a valid sample (`<hash>` is 64 lowercase hex). `[…]` optional parts are checked both with and without.
- [ ] **Step 4: Run** the filter, then the whole CLI test project. Expected: PASS, existing sync command tests unchanged.
- [ ] **Step 5: Commit** (`test(sync): check documented command lines against the CLI's parsers (#402)`).

### Task 3: The guide

**Files:**
- Create: `docs/git-sync.md`
- Modify: `README.md` (reference table), `docs/configuration.md` (git sync paragraph), `docs/commands.md` (git sync section), `tests/TotalRecall.Cli.Tests/Docs/DocCommandLinesTests.cs`

- [ ] **Step 1: Failing test** `Guide_command_lines_are_accepted`: reads `docs/git-sync.md` from the repository root; asserts `Problems` is empty and `Count` > 0. Run; expected FAIL (no file).
- [ ] **Step 2: Write the guide**: the eleven sections of the spec, in order (the local search is written `total-recall memory export > <path>`), procedures taken from Task 1's record and saying what was observed. Claims about flags, statuses and settings are checked against the code and `docs/configuration.md`.
- [ ] **Step 3: Link it** from the three documents.
- [ ] **Step 4: Run** the filter and `npm run test:shim`. Expected: PASS (`host-docs.test.js` included).
- [ ] **Step 5: Commit** (`docs(sync): add the git sync guide (#402)`).

### Task 4: The skill

**Files:**
- Create: `skills/sync-setup/SKILL.md`
- Modify: `tests/TotalRecall.Cli.Tests/Docs/DocCommandLinesTests.cs`, `pi/package.test.js`, `copilot/manifest.test.js`, `codex/manifest.test.js`, `cursor/manifest.test.js`, `docs/hosts/claude-code.md`, `copilot-cli.md`, `cursor.md`, `codex-cli.md`

- [ ] **Step 1: Failing tests:**
  - `Skill_command_lines_are_accepted`: `Problems` empty with exactly the two engine-path lines allowed, `Count` > 0;
  - in each manifest test: `<declared skills dir>/sync-setup/SKILL.md` exists; in `pi/package.test.js`: `files` ships `skills/sync-setup/SKILL.md` and `pi.skills` stays undefined;
  - front matter: `name: sync-setup` and a non-empty `description`; both engine paths appear quoted (`node "<skill dir>/../../bin/start.js"`, `node "<skill dir>/../../cursor/cli.js"`).
- [ ] **Step 2: Run** the filter and `npm run test:shim`. Expected: FAIL.
- [ ] **Step 3: Write the skill** from the spec's "The skill" section: one file, the eight steps, the safety rules; link `https://github.com/strvmarv/total-recall/blob/main/docs/git-sync.md`. Add to each of the four host pages how to start it, without claiming it was observed on that host.
- [ ] **Step 4: Run** both. Expected: PASS.
- [ ] **Step 5: Commit** (`feat(sync): add the sync-setup skill (#402)`).

### Task 5: `/sync-setup` on pi, and the contributor records

**Files:**
- Create: `pi/syncSetup.js`, `pi/syncSetup.test.js`
- Modify: `pi/extension.js`, `pi/extension.test.js`, `docs/hosts/pi.md`, `AGENTS.md` (WHERE TO LOOK, pi paragraph), `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md`

**Interfaces:**
- Produces: `syncSetupText(args, skillPath)` and `registerSyncSetup(pi, { hookable, skillPath })`, the shapes of `developText` / `registerDevelop` in `pi/develop.js`; command name `sync-setup`.

- [ ] **Step 1: Failing tests**, mirroring `pi/develop.test.js`: the text names the skill path and ends with the arguments verbatim; blank arguments add none; not hookable gives the warning `sync-setup is not active in this session` and sends nothing; busy session delivers as `followUp`; a throwing `registerCommand` is swallowed; the extension registers `sync-setup` beside `develop`.
- [ ] **Step 2: Run** `npm run test:shim`. Expected: FAIL.
- [ ] **Step 3: Implement** and register in `createExtension`.
- [ ] **Step 4: Run** `npm run test:shim`. Expected: PASS.
- [ ] **Step 5: Update** `docs/hosts/pi.md`, `AGENTS.md`, and add `### 4 part 3. the sync-setup skill and the git sync guide (#402)` with the issue's criteria, before `## 5.`.
- [ ] **Step 6: Commit** (`feat(pi): add /sync-setup (#402)`).
- [ ] **Step 7 (controller, at the pull request):** the body marks the owner's evidence (a sync between two real machines and a forced `repo-exists`) as pending, and says not to merge without it. It also notes that the guide writes `memory export > <path>` where the spec's section 10 says `--out <file>`, because the spec's own test rule rejects that option.
