# develop Without Reading a GitHub Token Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The `develop` skill never reads a GitHub token; it checks the active `gh` account before every call that reaches GitHub.

**Architecture:** `skills/develop/scripts/ghpin.js` `run` asks `gh api user` for the active login and runs the tool only when it equals the expected `login`. The shell command forms and the account picker are removed, and every instruction file routes GitHub calls through `run`.

**Tech Stack:** Zero-dependency Node ESM, `node --test`, Markdown.

**Spec:** `docs/superpowers/specs/2026-12-24-develop-no-token-read-design.md` (read-only).

## Global Constraints

- Node 20 or later; no new dependencies.
- No script or instruction under `skills/develop/` reads a token (`gh auth token`) or sets `GH_TOKEN`. Neither is `GH_TOKEN` or `GITHUB_TOKEN` inspected.
- The skill never runs `gh auth switch`.
- `GH_HOST=github.com` is set for the account lookup and the tool.
- `gh auth git-credential` stays git's credential helper.
- A refusal is `{ok:false, status:null, httpStatus:null, error:'account-mismatch'|'account-unknown', ...}` and removes `out`.
- The script keeps its name `ghpin.js`.
- Commits carry no AI attribution (no `Co-Authored-By`, no "generated with" line).
- Run tests from the worktree root with `node --test skills/develop/scripts/<file>.test.js`; all shim tests with `npm run test:shim`.

## Review Focus

- `git -C <dir> -c <k=v> push` or any subcommand not on the local list: the account is checked (fail closed).
- The lookup answers with another letter case or a trailing CRLF: it matches.
- The lookup exits 0 with empty or non-login output: `account-unknown`, nothing runs.
- A stale `out` file exists when a call is refused: it is removed, so no caller reads old data.
- The login lookup fails with an HTTP status in stderr (404, 403): `httpStatus` stays `null`, so `counted.js` cannot read it as "no write access".

---

### Task 1: Account check in the runner

**Files:**
- Modify: `skills/develop/scripts/ghpin.js` (`runTool`, the CLI `dispatch`, `SUBCOMMANDS`, the header comment)
- Test: `skills/develop/scripts/ghpin.test.js`
- Modify: `skills/develop/SKILL.md` (preflight names `node <skill dir>/scripts/ghpin.js whoami`, which `skill.test.js` requires for every subcommand)
- Test: `skills/develop/scripts/skill.test.js`

**Interfaces:**
- Produces: `export function whoami(deps): {ok:true, login:string} | {ok:false, status:null, httpStatus:null, error:'account-unknown', stderr:string}`; CLI `node ghpin.js whoami` printing it.
- Produces: `runTool(deps, {tool, login, args, out?, stdin?})` where `login` is the expected account. Mismatch result: `{ok:false, status:null, httpStatus:null, error:'account-mismatch', active:<login>, stderr:''}`.
- Produces: the lookup is exactly `spawn('gh', ['api','user','--jq','.login'], {env:{...process.env, GH_HOST:'github.com'}, maxBuffer})`, no `shell`.

- [ ] **Step 1: Write the failing tests.** Replace the token-based `fakeSpawn`/`stubSpawn` so the first call answered is `gh api user --jq .login`, delete the token tests (empty token, token trimmed, token masked) and add:

```js
const ME = { status: 0, stdout: Buffer.from('strvmarv\n'), stderr: Buffer.alloc(0) };
const isLookup = (cmd, args) => cmd === 'gh' && args.join(' ') === 'api user --jq .login';
```

Tests and their assertions:
  - `runTool: another active account runs nothing and removes out`: lookup `other\n`; result deep-equals `{ok:false,status:null,httpStatus:null,error:'account-mismatch',active:'other',stderr:''}`; `calls.length === 1`; `out` does not exist.
  - `runTool: a failed, empty or non-login lookup is account-unknown`: lookups `{status:1,stderr:'gh: (HTTP 404)'}`, `{status:0,stdout:''}`, `{status:0,stdout:'{"message":"x"}'}`; each gives `error:'account-unknown'`, `status:null`, `httpStatus:null`, one call, no `out`.
  - `runTool: the login matches in any letter case, with CRLF`: lookup `StrvMarv\r\n` runs the tool.
  - `runTool: local git reads run with no lookup`: for `['show','x']`, `['rev-parse','HEAD']`, `['ls-tree','x']`, `['merge-base','a','b']`, and `['-C','/r','rev-parse','HEAD']`: exactly one call, and it is `git`.
  - `runTool: every other call is checked`: for git `['fetch']`, `['push']`, `['ls-remote']`, `['worktree','add','x']`, `['frobnicate']`, `['-C','/r','push']`, `['-C','/r','-c','a=b','show']`, `[]`, and gh `['api','x']`, `['show']`: first call is the lookup.
  - `runTool: no token is read or set`: with `GH_TOKEN` unset in the parent, no call's args start with `auth`, and no call's `opts.env.GH_TOKEN` exists.
  - `whoami: prints the active login` and `whoami: a failed lookup is account-unknown`.
  - Keep the `GH_HOST`, environment, stdin, out-bytes, maxBuffer and failure tests, updating their fake answers. Update the `SUBCOMMANDS` test to include `whoami`, but leave `whoami` out of its `cli([name])` loop (it would call the real `gh api user`), or run it with a `PATH` that holds no `gh` and assert only that the error is not `unknown subcommand`.

- [ ] **Step 2: Run** `node --test skills/develop/scripts/ghpin.test.js`. Expected: the new tests FAIL.
- [ ] **Step 3: Implement.** A shared `activeLogin(spawn)` used by `whoami` and `runTool`; validate the answer with `isLogin`; compare lowercased. The lookup is skipped only when `tool === 'git'` and, after removing one leading `-C <dir>` pair, `args[0]` is in `['show','rev-parse','ls-tree','merge-base']`. Remove the token fetch, `GH_TOKEN` and the `split(token)` masking.
- [ ] **Step 4: Run** `node --test skills/develop/scripts/*.test.js`. Expected: all PASS.
- [ ] **Step 5: Commit** `feat(develop): check the active gh account instead of reading a token (#284)`.

### Task 2: Remove the picker and shell forms; rewrite preflight

**Files:**
- Modify: `skills/develop/scripts/ghpin.js`, `skills/develop/scripts/ghpin.test.js`, `skills/develop/SKILL.md`, `skills/develop/scripts/skill.test.js`

**Interfaces:**
- Consumes: `whoami` and `runTool` from Task 1.
- Produces: `SUBCOMMANDS = ['scratch','run','whoami','cleanup']`. `qualifies`, `pickAccount`, `command`, the quoting helpers and the `pinned-commands` golden are gone; the `admin`/`maintain`/`push` rule is stated in `SKILL.md` only.
- `skill.test.js`: drop `'pinned-commands'` from the golden list (about line 34), set the ghpin row (about line 127) to `['scratch','cleanup','whoami','run']`, and in the test about line 434 drop only the golden assertion (keep the CLI-name, pi-term and `review=self` checks).

- [ ] **Step 1: Failing test.** `SUBCOMMANDS` deep-equals `['scratch','run','whoami','cleanup']`, and `cli(['pick'])` and `cli(['command'])` give `{ok:false,error:'unknown subcommand'}`. Delete the `qualifies`, `pickAccount`, `command` and PowerShell tests and the golden read, and make the `skill.test.js` edits above.
- [ ] **Step 2: Run** `node --test skills/develop/scripts/ghpin.test.js`. Expected: FAIL.
- [ ] **Step 3: Delete the code.** Update the file header comment.
- [ ] **Step 4: Rewrite `SKILL.md`** per the spec's "The expected account", "Instructions" and Resume paragraphs: the Preflight lead about line 187 ("its own pinned `gh` calls"), preflight check 4 (the expected account, `whoami`, the permission read with `qualifies` rules, the profile's `gh.account`, the stop message naming `GH_CONFIG_DIR`, switching, and that an exported `GH_TOKEN`/`GITHUB_TOKEN` overrides the stored account; reads before the expected account is known use the active one; the expected login is written in the progress notes and never re-learned mid-run); the resume rule (issue's `progress.fields.gh`, else pin `definedBy`, when the profile names no account: ask, stop with no one to ask); one retry for `account-unknown`, none for `account-mismatch`, both blocker 3 terminal-only; every GitHub and network `git` call through `ghpin.js run`, in subagent prompts too, with `out` to read and `-C <dir>` for worktrees; delete "Pinned command forms"; preflight check 8 advisory without `GH_TOKEN=$(...)`; the SSH note stays; the Files list and script list no longer mention `pick`.
- [ ] **Step 5: Run** `node --test skills/develop/scripts/*.test.js`. Expected: all PASS.
- [ ] **Step 6: Commit** `feat(develop): pick one expected account and run every GitHub call through the runner (#284)`.

### Task 3: Remaining instruction files and the guard test

**Files:**
- Modify: `skills/develop/define.md`, `deliver.md`, `followup.md`, `handoff.md`, `blockers.md`, `profile.md`, `tutorial.md`, `review-contract.md` (only where it names a changed thing)
- Create: `skills/develop/scripts/no-token.test.js`
- Modify: `scripts/run-shim-tests.js` only if `SHIM_TEST_TARGETS` does not already pick the new file up

**Interfaces:**
- Consumes: the wording and rules Task 2 put in `SKILL.md`; refer to them, do not restate them.

- [ ] **Step 1: Failing test** `no-token.test.js`: walk every file under `skills/develop/`, skipping `*.test.js` and `scripts/fixtures/`, and assert no file matches any of `/gh auth token/`, `/['"]auth['"]\s*,\s*['"]token['"]/`, `/\bGH_TOKEN(['"]\])?\s*=(?!=)/`, `/[{,]\s*['"]?GH_TOKEN['"]?\s*:/`, `/pinned (gh |git |command )?forms?/i`, `/four pinned/i`, `/pinned (commands?|account)|pinned to (that|the chosen) account|, pinned(?= through|[.,)])/i`, `/account pin(ning)?\b|picked login/i`, `/ghpin\.js (command|pick)/`; the three token patterns (`gh auth token`, the argv form, the two `GH_TOKEN` ones) apply to every scanned file, and the wording patterns (from `pinned (gh |...)` on) apply to `.md` files only, because `history.js` has an unrelated variable `pinned`; the failure message lists `file:line`. "Pinned by `bodyHash`" and pinned directives must not match. A second test proves the scan sees offenders and ignores prose: hits for `GH_TOKEN="$t" gh`, `export GH_TOKEN=abc`, `env['GH_TOKEN'] = t`, `{ GH_TOKEN: t }` and `['auth', 'token']`; no hit for "an exported `GH_TOKEN` overrides the stored account" or "pinned by `bodyHash`".
- [ ] **Step 2: Run** `node --test skills/develop/scripts/no-token.test.js`. Expected: FAIL, listing the remaining mentions.
- [ ] **Step 3: Edit the files** the failure lists and the spec names: `define.md` Conventions and Rules, `deliver.md` conventions, implementer-prompt bullet (each prompt carries the `ghpin.js run` rule and the expected login) and Finish, `followup.md`, `handoff.md`; Also the lines the guard may not list: `deliver.md` 94, 202, 290, 342 and 414, `define.md` 11, 25, 283, 326 and 329, `followup.md` 21, `profile.md` 61 and 112. A push written as bare `git push` becomes `git -C <worktree> push origin <branch>` through `run`. `blockers.md` adds `account-mismatch`/`account-unknown` to the terminal-only kinds (nothing posted, nothing pushed, work still committed locally by Saving work); `profile.md` says `gh.account` must be the active account; `tutorial.md` matches. `GH_TOKEN` may be named in prose that warns about an exported variable.
- [ ] **Step 4: Run** `npm run test:shim`. Expected: all PASS, and the output includes `no-token.test.js`.
- [ ] **Step 5: Commit** `docs(develop): route every instruction through the account check (#284)`.

### Task 4: Repository documentation

**Files:**
- Modify: `docs/develop.md`, `README.md` (the docs table says "account pinning": say "the expected account"), `AGENTS.md` (the `develop skill` section's "Pinned `gh`/`git`" bullet)

**Interfaces:**
- Consumes: behaviour from Tasks 1 to 3.

- [ ] **Step 1: `docs/develop.md`.** Replace "Account pinning" and both code blocks with: the expected account and the stop; the check before every call that reaches GitHub; a second account per project through `GH_CONFIG_DIR` (for Claude Code, `env` in `.claude/settings.local.json`), observed only on macOS with gh 2.93.0 and keychain storage, not on Linux or Windows; an exported `GH_TOKEN`/`GITHUB_TOKEN` overrides the stored account; what is not covered (another session switching between check and call; with an SSH remote the key decides the push identity). Shorten the allowlist: the skill's CLIs including `ghpin.js run` and `whoami`, local `git`, verify commands; no pinned forms.
- [ ] **Step 2: `AGENTS.md`.** Rewrite the bullet: every `gh` and network `git` call goes through `ghpin.js run`, which refuses when the active account is not the expected one; no token is read; never `gh auth switch`.
- [ ] **Step 3: Verify** `grep -rnE 'gh auth token|GH_TOKEN="|four pinned|pinned forms' docs/develop.md AGENTS.md`. Expected: no output. Run `npm run test:shim`. Expected: all PASS (`scripts/host-docs.test.js` included).
- [ ] **Step 4: Commit** `docs(develop): describe the account check and GH_CONFIG_DIR setup (#284)`.
