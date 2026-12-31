# sync init creates the repository, and init and join run the first sync: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `total-recall sync init` creates a private GitHub repository with `gh` and syncs; `sync join` accepts `owner/name` and syncs.

**Architecture:** Pure rules (names, addresses, suggested commands, refusal names) go in `TotalRecall.Core`. A contained `gh` client goes in Infrastructure behind `IGhClient`. `SyncSetupService` gains the create flow over the existing init core; the CLI runs the first sync through `SyncNowService` after setup.

**Tech Stack:** .NET 10 NativeAOT, C# shell, F# core, xUnit; panel mod in plain JS.

**Spec:** `docs/superpowers/specs/2026-12-30-sync-init-creates-repository-design.md` (read it and its parent; read `AGENTS.md`).

## Global Constraints

- No F# format strings or interpolation under `src/` F# (`sprintf`, `%A`, `$"..."`); Core unions are printed only through explicit name functions.
- No reflection-based JSON: parse `gh` output with `JsonDocument`.
- Never write into a repository unless `gh` says private and it has no refs; never force-push; never delete anything.
- No usage error or log line repeats an argument value that was refused.
- Everything read from `gh` or a repository is data: print only the program's own words, parsed numbers, parsed dates and validated names.
- Every refusal added here exits 1. Existing refusal names and exit codes do not change.
- Tests use no network and no real GitHub. A test that starts git or `sh` carries `[GitFact]` / `[GitTheory]` / `[GitShFact]` (CLI tests: `[GitAvailableFact]`); run them with `TR_GITSYNC_TESTS=1`.
- Commit messages are conventional (`feat:`, `test:`, `docs:`) with no co-author or AI trailer of any kind.
- The spec file is read-only.

## Review Focus

- `gh` answers that are not the expected JSON (an HTML error page, an empty body, a captive portal): `failed`, never read as "absent" (Task 2).
- A login or repository name from `gh` with unexpected characters: validated before it reaches an address or a printed command (Tasks 2, 3).
- `sync join ./dir`, `join a/b/`, `join a/b/c`, `join /abs/path`: never read as `owner/name` (Task 1).
- The first sync throwing (no embedding model, a locked database): setup stands, exit 0, one note (Task 4).
- A second `sync init` after a half-finished one (repository exists, empty): the suggested command works as printed (Task 3).

---

### Task 1: Core rules for names, addresses, suggestions and refusals

**Files:**
- Create: `src/TotalRecall.Core/SyncGitHub.fs`
- Modify: `src/TotalRecall.Core/TotalRecall.Core.fsproj` (compile `SyncGitHub.fs` before `SyncSetup.fs`), `src/TotalRecall.Core/SyncSetup.fs`
- Test: `tests/TotalRecall.Core.Tests/SyncGitHubTests.fs` (add to that project's fsproj)

**Interfaces (Produces):** module `TotalRecall.Core.SyncGitHub`:

```fsharp
[<Literal>] val DefaultRepositoryName: string = "total-recall-sync"
val isOwner: string -> bool                          // ASCII letters, digits, '-'; non-empty; no leading '-'
val normalizeName: string -> string option           // drop one trailing ".git"; then 1..100 of [A-Za-z0-9._-], not "." or ".."
val tryOwnerName: string -> (string * string) option // exactly one '/', no ':', isOwner, normalizeName
val address: protocol: string -> owner: string -> name: string -> string
    // "ssh" -> "git@github.com:o/n.git"; anything else -> "https://github.com/o/n.git"
type ManifestFact = | Readable of int | Newer of int | NoManifest | ManifestUnknown
type Facts = { Private: bool option; Empty: bool option; Manifest: ManifestFact; LastCommit: string option }
type Suggestion = | UseExisting | Join | UpdateThenJoin | OtherName
val suggest: Facts -> Suggestion
val initCommand: name: string option -> branch: string option -> useExisting: bool -> string
    // "total-recall sync init --use-existing --name n --branch b" (flags in that order, omitted when not given)
val joinCommand: owner: string -> name: string -> branchGiven: bool -> branch: string -> string
    // "total-recall sync join o/n", plus " --branch b" when branchGiven or branch <> "main"
val factLines: Facts -> string list
    // "note: visibility: private|public|unknown", "note: empty: yes|no|unknown",
    // "note: manifest: format <n>|newer format <n>|none|unknown", "note: last commit: <yyyy-MM-dd>|unknown"
```

`SyncSetup.Refusal` gains `NoGh` (`"no-gh"`) and `AlreadySetUp` (`"already-set-up"`).

`suggest`: `Private = Some true` and `Empty = Some true` → `UseExisting`; private and `Readable` → `Join`; private and `Newer` → `UpdateThenJoin`; everything else → `OtherName`.

- [ ] **Step 1: Write failing tests** covering, as theories: `tryOwnerName` accepts `me/total-recall-sync` and `me/x.git` (name `x`); rejects `./x`, `a/b/`, `a/b/c`, `/abs/path`, `-a/b`, `a/..`, `a/.git`, `git@github.com:a/b`, `https://github.com/a/b`, `a b/c`, and a 101-character name. `address "ssh"` and `address "https"`. One case per `suggest` row, plus public-with-newer-manifest → `OtherName`. The exact strings of `initCommand`, `joinCommand` and `factLines`. `refusalName NoGh = "no-gh"`, `refusalName AlreadySetUp = "already-set-up"`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests` — expect a compile failure (module missing).
- [ ] **Step 3: Implement** with string concatenation only; `ToString` with `CultureInfo.InvariantCulture` for numbers.
- [ ] **Step 4: Run** the same command — expect PASS (`NoFormatStringsTests` included).
- [ ] **Step 5: Commit** `feat: rules for GitHub repository names and sync setup suggestions (#400)`.

### Task 2: A contained `gh` client

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GhClient.cs` (interface and results), `GhCli.cs` (the process implementation)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GhCliTests.cs`

**Interfaces (Consumes):** `GitExecutable.TryFindProgram("gh", pathVariable)` (`.exe` only on Windows), `SensitiveContentScanner.Redact`, `SyncGitHub.isOwner` / `normalizeName`.

**Interfaces (Produces):**

```csharp
public enum GhFailure { NotSignedIn, Unreachable, NotFound, NameExists, Other }
public sealed record GhResult<T>(T? Value, GhFailure? Failure, string Message) { public bool IsOk => Failure is null; }
public sealed record GhRepository(string Owner, string Name, bool? Private);
public interface IGhClient
{
    Task<GhResult<string>> LoginAsync(CancellationToken ct);                       // gh api user -> .login
    Task<string?> ProtocolAsync(CancellationToken ct);                             // gh config get git_protocol --host github.com; "ssh" | "https" | null
    Task<GhResult<GhRepository>> GetAsync(string owner, string name, CancellationToken ct);       // GET repos/o/n
    Task<GhResult<GhRepository>> CreatePrivateAsync(string name, CancellationToken ct);           // POST user/repos -f name= -F private=true
    Task<GhResult<bool>> HasRefsAsync(string owner, string name, CancellationToken ct);           // GET repos/o/n/git/matching-refs/  (409 "Git Repository is empty" -> false)
    Task<GhResult<byte[]>> ReadFileAsync(string owner, string name, string path, string branch, CancellationToken ct);  // contents API, base64, at most 64 KiB
    Task<GhResult<DateTimeOffset>> LastCommitAsync(string owner, string name, string branch, CancellationToken ct);     // commits?sha=&per_page=1
}
public sealed class GhCli : IGhClient
{
    public static GhCli? TryCreate(string? pathVariable = null);   // null when gh is not on the PATH
    internal GhCli(string executable, TimeSpan timeout);
}
```

Every `api` call passes `--hostname github.com`. The child environment is the parent's with `GH_HOST`, `GH_REPO`, `GH_DEBUG`, `DEBUG`, `GH_FORCE_TTY`, `CLICOLOR_FORCE` removed and `GH_PROMPT_DISABLED=1`, `NO_COLOR=1`, `GH_NO_UPDATE_NOTIFIER=1` set; `GH_TOKEN` is neither read nor changed by total-recall. No shell (`ProcessStartInfo.ArgumentList`), stdin closed, stdout capped at 1 MiB, stderr capped, process tree killed at the 30 s limit (`Unreachable`) or on cancellation. Failure mapping: exit 4 or "HTTP 401" → `NotSignedIn`; "HTTP 404" → `NotFound`; "HTTP 422" with "name already exists" in the stderr text or in the JSON error body on stdout → `NameExists`; connection errors ("error connecting", "dial tcp", "timeout") → `Unreachable`; else `Other`. Output that is not the expected JSON is `Other`, never `NotFound`. `Message` is the redacted stderr's last non-empty line, at most 300 characters.

- [ ] **Step 1: Write failing tests** with a stub `gh` shell script in a temp directory (`[GitShFact]`), which appends its arguments and the watched variables to a log and answers from files: each method's success parse; exit 4 → `NotSignedIn`; 404 → `NotFound`; 422 with the phrase on stderr, and again only in the stdout body → `NameExists`; `<html>` with exit 0 → `Other`; the 409 empty answer → `HasRefs` false; a `sleep` past a 1 s limit → `Unreachable`; the log shows `--hostname github.com`, `GH_HOST` unset when the test set it, `GH_PROMPT_DISABLED=1`; a `ghp_` token in stderr is not in `Message`; `TryCreate` with an empty PATH directory is null.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter GhCliTests` — expect failure.
- [ ] **Step 3: Implement** the two files.
- [ ] **Step 4: Run** the same command — expect PASS.
- [ ] **Step 5: Commit** `feat: contained gh client for git sync setup (#400)`.

### Task 3: The create flow and `join owner/name` in `SyncSetupService`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.cs` (split `PrepareAsync`; env record), `SyncSetupService.Init.cs`, `SyncSetupService.Join.cs`, `SyncEnvironmentFactory.cs`
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.Create.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncSetupCreateTests.cs`, `FakeGh.cs`; extend `SyncSetupTestSupport.cs` (`SetupRig.Gh`, `SetupRig.Redirect`), `SyncSetupJoinTests.cs`

**Interfaces (Consumes):** Task 1's `SyncGitHub`, Task 2's `IGhClient` / `GhCli.TryCreate`.

**Interfaces (Produces):**

```csharp
// one new trailing, optional member of SyncSetupEnvironment
Func<IGhClient?>? Gh = null                                           // null or a null result: no gh

public Task<SetupResult> InitCreateAsync(string? name, bool useExisting, string? branch, bool syncFollows = false, CancellationToken ct = default);  // name already normalized
public Task<SetupResult> InitAsync(string address, string? branch, bool syncFollows = false, CancellationToken ct = default);
public Task<SetupResult> JoinAsync(string addressOrOwnerName, string? branch, bool syncFollows = false, CancellationToken ct = default);
```

`SyncEnvironmentFactory.Create` sets `Gh: () => GhCli.TryCreate(pathVariable)`.

Rules (spec, "`sync init` without `--url`"):
- `PrepareAsync` splits into local checks (load error; branch; config render, using a placeholder github.com address on the create path; mode; git found and new enough, using `GitSyncPaths.For(db, placeholder)` for the version call because `GitClient` needs a clone path; fingerprint; lock; database probe, open, migrate) and address binding (address check, paths, client, public check). The `--url` and `join` paths keep today's order of refusals: the address is checked before anything is created.
- `InitCreateAsync`: effective mode `git` → `already-set-up` (before every other check; text names `total-recall sync leave` and `total-recall sync now`). Then local checks, holding the lock to the end. No gh → `no-gh`; `LoginAsync` `NotSignedIn` → `needs-auth`; both texts name `gh auth login` and `sync init --url`; `Unreachable` → `unreachable`; else `failed`. A login failing `isOwner` → `failed`. `env.Report("GitHub account: <login>")`.
- `GetAsync`: `NotFound` → create. Any other failure → `unreachable` or `failed` (never create).
- Create: `NameExists` → `repo-exists` (one text: run the command again to see what it holds; if the name still looks absent, check `gh`'s access or choose another `--name`). `Unreachable`, `Other`, or cancellation → refusal plus `note: the repository may have been created: run \`<initCommand useExisting>\``. Result `Private == false` → `public-repo`; `Private == null` → `failed` with that note; nothing pushed either way. A result whose owner/name differ (ignoring case) → `repo-exists`, redirected.
- Present: owner/name differ from asked (ignoring case) → `repo-exists`, "choose another name with --name", nothing else read. Without `useExisting` → `repo-exists` with notes `factLines` + `note: run: <command>` (or, for `OtherName`, `note: choose another name with --name`; `UpdateThenJoin`: `note: update total-recall, then run: <join>`). With `useExisting`: `Private == false` → `public-repo`; `null` → `failed`, "gh did not say whether the repository is private". Continue only on `true`; a `repo-exists` from the init core's ref check then gets the same facts notes.
- Facts: `HasRefsAsync` (Empty = not), `ReadFileAsync("manifest.json", branch)` → `ManifestFile.Parse` (`Ok` → `Readable 1`, `Newer` → `Newer NewerVersion`, `NotFound` → `NoManifest`, else unknown), `LastCommitAsync` → `yyyy-MM-dd` UTC. Each failure is `unknown`.
- Address = `SyncGitHub.address` with `ProtocolAsync() ?? "https"`; then bind (the public check still runs: a public probe answer refuses even when `gh` said private) and `InitCoreAsync`.
- After the repository was created or accepted, a refusal gets notes: always `note: the repository <owner>/<name> exists on GitHub`; then, if the failure was in the push phase, both `initCommand useExisting` and `joinCommand`; in the record phase, `joinCommand`; else `initCommand useExisting`. An `unreachable` whose text is the "not found or is not readable" one becomes `needs-auth`; every `needs-auth` here names an ssh key and `gh auth setup-git`.
- Suggested commands use `name` only when the person gave `--name`, and `--branch` only when given (`joinCommand` also when the branch is not `main`).
- `JoinAsync`: `tryOwnerName` succeeds → protocol from `Gh?.Invoke()?.ProtocolAsync()`, else `https` → address. For that form only, the not-found `unreachable` text gains "; check that your ssh key or git credentials are for an account that can read it (`gh auth setup-git`)".
- A successful create path says `created the private repository <owner>/<name>` as its first line (also with `useExisting` when the name was absent); the absent-name tests assert it with and without `useExisting`.
- `syncFollows: true` → the success line is `this machine is set up for git sync (storage.mode = "git")` without the `sync now` advice.

- [ ] **Step 1: Write `FakeGh : IGhClient`** (scripted results per method, a `Calls` list; `CreatePrivateAsync` may run a callback that makes the bare repository) and give `SetupRig` a `Gh` property and `Redirect(string githubAddress, string bareRepository)`, which appends `url.<bare>.insteadOf <address>` to the test's global git config file (`File.AppendAllText(GitEnv.GitConfigPath, ...)`, never `WriteGitConfig`, which overwrites; the client honours `GIT_CONFIG_GLOBAL`). Append that section after the rig writes its normal or hostile config, because `WriteGitConfig` overwrites the file. The setup code then sees the real github.com address, so the public check runs: assert `StubProbe.Calls` in the public-repository cases.
- [ ] **Step 2: Write failing tests** (`[GitFact]`), one per case: absent → one `Create` call, the bare repository holds the manifest, result exit 0 and config mode `git`; present without `useExisting`, one per `Suggestion` row, asserting the exact note lines and that the bare repository and config are unchanged; `useExisting` on an empty private one succeeds; on one with the branch → `repo-exists` with facts; with other refs → `not-empty`; public → `public-repo`; `Private = null` with a probe returning null → `failed`, nothing pushed; `gh` public with probe null → `public-repo`; probe 200 with `gh` private → `public-repo`; redirected name; no gh; signed out; `already-set-up` with no `gh` call; bad `--branch` and each other failed local check → `Gh.Calls` empty; lost create race; create timeout note; push fault after creation → notes hold the exact commands with `--name` and `--branch`; git "not found" after create → `needs-auth`; running the suggested `--use-existing` command after a failed push succeeds. In `SyncSetupJoinTests`: `join acct/name` on a second rig receives the first's repository (ssh and https addresses asserted in the stored config, https with no gh); `join ./x` stays `bad-remote`.
- [ ] **Step 3: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "SyncSetup"` — expect failure.
- [ ] **Step 4: Implement.**
- [ ] **Step 5: Run** the same command — expect PASS, existing setup tests unchanged.
- [ ] **Step 6: Commit** `feat: sync init creates the repository with gh and join takes owner/name (#400)`.

### Task 4: CLI arguments and the first sync

**Files:**
- Modify: `src/TotalRecall.Cli/Commands/Sync/SyncCommandBase.cs`, `InitCommand.cs`, `JoinCommand.cs`, `LeaveCommand.cs`, `StatusCommand.cs`, `UnblockCommand.cs` (only for the parse type; `UnblockCommand` carries its hash in the second slot today, so keep what it parses)
- Create: `src/TotalRecall.Cli/Commands/Sync/FirstSync.cs`
- Modify: `scripts/aot-sync-smoke.sh` (lines 216-233: `sync init` and `sync join` now sync at once, so the following `sync now` checks for `pushed ` and `pulled: ` would fail; move those checks to the `init` and `join` output, which also runs the first sync under AOT)
- Test: `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs` (and any other test that runs `init` or `join` through the CLI: add `--no-sync` there when it does not test the sync)

**Interfaces (Consumes):** Task 3's service methods; `SyncNowService`, `SyncSetupFactory.CreateReview`, `CancelKeyScope`, `SyncCommandBase.Print`.

**Interfaces (Produces):**

```csharp
protected sealed record SetupArgs(string? Address, string? Branch, string? Name = null, bool UseExisting = false, bool NoSync = false);
// InitCommand and JoinCommand: public ctor() and public ctor(Func<IEmbedder>? embedder, CancellationToken? cancellation), as NowCommand
internal static class FirstSync { public static Task RunAsync(Func<IEmbedder>? embedder, CancellationToken? cancellation); }
```

Rules:
- Usage lines: `total-recall sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync]`, `total-recall sync init --url <repository> [--branch <name>] [--no-sync]`, `total-recall sync join <repository | owner/name> [--branch <name>] [--no-sync]`. `Description` of both commands names the new forms.
- Exit 2: `--url` with `--name` or `--use-existing`; a `--name` that `normalizeName` refuses (the value is never echoed); a repeated flag; a missing value; unknown option.
- After a result with exit 0 from `init` or `join` and no `--no-sync`: print the setup result, then `FirstSync`. It builds a fresh review environment (the config is read again), runs `SyncNowService` under `CancelKeyScope` unless a token was given, prints its lines and notes, and does not print its `refused:` line. Exit code of the command stays 0. A result exit other than 0 and 3 adds `note: the first sync did not finish cleanly (<refusal name>: <text>): run \`total-recall sync now\`` (without the parenthesis when there is no refusal). Any exception except `OutOfMemoryException` is logged with `ExceptionLogger.LogChain` and gives the same note with the reason `failed: <message>`.
- The setup service disposes its lock and connection before `FirstSync` starts.
- The setup call itself also runs under `CancelKeyScope` when no token is injected, so Ctrl-C during creation gives the "may have been created" note.
- CLI tests that start git use `[GitAvailableFact]` (`tests/TotalRecall.Cli.Tests/GitAvailableFact.cs`).

- [ ] **Step 1: Write failing tests** through `CliApp.RunAsync` with a fake embedder registered command: `sync init --url <bare>` prints the setup lines then the `sync now` report and exits 0, and the bare repository has a memory commit when the database held a memory; `--no-sync` output is today's (with the advice) and has no report; `join` likewise; a throwing embedder → exit 0, the note, config still `git`; each usage error exits 2 and does not echo the value.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests --filter Sync` — expect failure.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the same command — expect PASS.
- [ ] **Step 5: Commit** `feat: run the first sync after sync init and join (#400)`.

### Task 5: The panel passes `--no-sync`

**Files:**
- Modify: `hooks/panel/sync-logic.js` (`setupArgv`), `hooks/panel/sync-logic.test.js`, `hooks/panel/register.test.ts` (the expected argv), `docs/panel.md` (lines 283 and 402)

**Produces:** `setupArgv('join', a)` → `['sync','join',a,'--no-sync']`; `setupArgv('start', a)` → `['sync','init','--url',a,'--no-sync']`.

- [ ] **Step 1: Update the expected arrays** in both test files.
- [ ] **Step 2: Run** `npm run test:shim` — expect the `setupArgv` cases to fail.
- [ ] **Step 3: Change `setupArgv`** and both sentences in `docs/panel.md`.
- [ ] **Step 4: Run** `npm run test:shim`, then `node scripts/panel-mod-copy.js <new temp dir outside the repo>` and `claude plugin test <that dir>` — expect PASS.
- [ ] **Step 5: Commit** `feat: the panel leaves the first sync to itself (#400)`.

### Task 6: Documentation and acceptance criteria

**Files:**
- Modify: `docs/commands.md`, `docs/configuration.md` (lines near 83 and 117), `PRIVACY.md` (item about git sync, line 55, and the sentence that lists what contacts GitHub), `AGENTS.md` ("Git sync setup verbs" row), `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md`, `README.md` only where it describes `sync init` or `join`

- [ ] **Step 1: Document** the three forms, `--name`, `--use-existing`, `--no-sync`, `already-set-up`, `no-gh`, the first sync, and that `sync init` without `--url` runs `gh` (which contacts GitHub as the signed-in account and creates a private repository). Add `### 4 part 1. sync init creates the repository (#400)` with the ticket's criteria to the acceptance-criteria file.
- [ ] **Step 2: Run** `npm run test:shim` — expect PASS (`scripts/host-docs.test.js`).
- [ ] **Step 3: Commit** `docs: sync init creates the repository (#400)`.
