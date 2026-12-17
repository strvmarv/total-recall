# A shorter Infrastructure test run on macOS Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the everyday run of `TotalRecall.Infrastructure.Tests` on macOS arm64 (the opt-in off, Tasks 7 to 9) at least 25% shorter in wall time (median of alternating idle-machine runs), by measuring where git processes come from, making the test repositories cheaper to build, and making the tests use the real git behind Apple's stub.

**Architecture:** Test code, with a small amount of wiring and documentation (the opt-in of Tasks 7 and 8 touches one CI line, the verify command and the notes). A baseline census (uncommitted instrumentation, kept as a patch outside the repo) says how many git processes are setup, assertion/read and code under test, and which helper starts each setup process. Then a module initializer puts a `git` symlink to the real CommandLineTools git first on the test process's `PATH` (macOS, Apple stub only), `PlumbingRepo` stops starting two processes per file by batching blob writes and index updates, and the same treatment goes down the helper list until setup is under 5%. A runner script outside the repo times alternating before/after runs.

**Tech Stack:** C# / xUnit 2.9 on .NET 10, real `git` 2.28+, zsh on macOS, python3 for summaries.

**Spec:** `docs/superpowers/specs/2026-12-16-faster-infrastructure-tests-design.md` (read-only: never edit it). Issue #213.

**Amendment (re-approval, 2026-12-17).** Tasks 1 to 6 are done and stand unchanged (measured: process counts fell 10.6%, the full run's wall time did not change). The owner then chose approach E of the spec: the sync tests that start git become opt-in on a local run (skipped with a stated reason unless `TR_GITSYNC_TESTS` or `CI` holds a true value). Tasks 7 to 9 build it, wire it into CI and the `/develop` verify, document it and measure the default local run. Global Constraints and Review Focus below are amended for it.

**Scratch directory** (outside the repo; holds the census patch, scripts and results): `SCRATCH=/var/folders/20/7_5xcqrj4ls_1fb3_m7w6byr0000gn/T/develop-4WyMnH`, with `$SCRATCH/measure/` for this plan's files. Create `$SCRATCH/measure/` in Task 1.

## Global Constraints

- Test code, notes and wiring only: changes live under `tests/TotalRecall.Infrastructure.Tests/`, plus notes in `CONTRIBUTING.md`, `docs/building.md` and `AGENTS.md`, one environment line on the test step of `.github/workflows/dotnet-ci.yml`, the `dotnet test` block of the verify command in `.github/develop.md`, and `skills/develop/scripts/profile.test.js` (it pins that text). `git diff --stat origin/main...HEAD` must list nothing under `src/` (the census of Tasks 1 and 4 edits `src/` temporarily and is always reverted, never committed).
- Every test keeps its own repositories, database and temporary directories; nothing mutable is shared between tests. Every git test still runs the real `git`.
- No test is removed, narrowed or weakened; no assertion, wait or timeout is removed or shortened. The only new tests are the ones this plan adds. No test is skipped because of the opt-in in CI or with it on; the opt-in skip (Task 7) is a real xUnit skip carrying a stated reason, never a filter, and a test that skips by design for its platform still does.
- The opt-in (Task 7): the attributes of the tests that start git (`[GitFact]`, `[GitTheory]`, `[GitShFact]`, `[NonRootShFact(RequiresGit = true)]`) skip the test unless `TR_GITSYNC_TESTS` or `CI` holds a true value (not empty after trimming, not `0` or `false` in any case); the switch is checked before anything probes git; tests of git discovery and selection (`GitExecutable`, `GitProcessTests`, `RealGitPathTests` with `ActiveGit`) and the tests that do not start git stay ungated; with the opt-in off, the run starts under 5% of the git processes of the opt-in-on full run, counting every git start.
- `GitExecutable`, `GitProcessTests` and the hostile-configuration tests pass unchanged and stay outside the opt-in.
- B applies only on macOS, only when the first `git` on `PATH` is `/usr/bin/git`, only after `xcrun --find git` exits 0 with an existing file that is not `/usr/bin/git`, and only after that git, started from its place in the new directory, answers `--version` and names an existing, non-empty `--exec-path`; otherwise it changes nothing. Apple's git finds its helpers at `../libexec/git-core` relative to the binary as started, so a lone symlink fails (probed on this Mac); the new prefix is `<tmp>/usr/bin/git` (a symlink to the real git, the only entry in `bin`) with `<tmp>/usr/libexec`, `<tmp>/usr/share` and, if present, `<tmp>/usr/etc` linked to the real prefix's directories, and only `<tmp>/usr/bin` goes on `PATH`; never the whole tools directory.
- Thresholds are shares of the git process count (started by the test process through `GitTestEnvironment.TryRunGit` or `GitProcess`), not of wall time. A is applied when setup is at least 20% of the GitSync tests' total, until the remaining setup is under 5%.
- The bar: median wall time of at least 3 alternating `dotnet test --no-build` runs per side with the opt-in off (`env -u CI` and `TR_GITSYNC_TESTS` unset), after at least 25% below before; the spreads overlapping (slowest after not below fastest before) adds runs up to 5 per side and then the medians decide. Idle means one-minute load average under 1.0 at the start of each run.
- No AI attribution and no `Co-Authored-By` trailer in any commit; commit author is the configured `strvmarv`. Never force-push, never `git stash`, never delete user data.
- Shell is zsh on macOS (the PowerShell note in `AGENTS.md` does not apply).

## Review Focus

- A Mac whose first `git` is Homebrew's, or with no `xcrun`, or Linux/Windows: `PATH` is untouched and the tests run as before (Task 2 pins each).
- The linked git cannot find its helpers (`--exec-path` is not an existing non-empty directory), or cannot `init`/`clone`: `PATH` is untouched (Task 2).
- A test that blobs a file, never commits, then reads it with `Git("cat-file", sha)`: the blob exists (Task 3 flushes before any `Git` call).
- A test that moves the source repository with `update-ref`, `fetch`, `read-tree` or `write-tree` between batched commits: the next `Commit` sees the real ref and index (Task 3).
- A 1 MiB + 1 byte blob, a symlink entry (`120000`), a gitlink (`160000` with a sha that is no object) and an executable (`100755`) staged together: the committed tree is byte-identical to the unbatched result (Task 3).
- `CI=false` or `TR_GITSYNC_TESTS=0` is set but off: the gated tests skip; `CI=true` with `TR_GITSYNC_TESTS=0` runs them (either true value turns them on); whitespace-only and mixed-case values follow the same rule (Task 7 pins each).
- With the opt-in off, no git process is started to decide a skip (the switch is checked before `git --version` is probed), and `ActiveGit`, `GitProcessTests` and `RealGitPathTests` still run (Task 7).
- A test that starts git through a plain `[Fact]`/`[Theory]`, or a raw `Process.Start` of git, that the gate misses: the process census of the opt-in-off run (every git start, by a PATH shim) must stay under 5% of the opt-in-on run, and the offender is gated (Task 7).
- A contributor or agent following an old command (`AGENTS.md`, `docs/building.md`, the PR checklist) silently skips the sync tests: every place that names `dotnet test` says how to switch them on, and CI and the verify command set the variable (Task 8).

---

### Task 1: Baseline census of git processes (uncommitted)

**Where:** every census (this task and Task 4) runs in its own worktree `.claude/worktrees/measure-census`, never in the feature worktree and never in `measure-before`, so no instrumented binary can reach a timed run. `git worktree add --detach /Users/strvmarv/source/total-recall/.claude/worktrees/measure-census $(git merge-base HEAD origin/main)` here; for a later census, after `git apply -R` has left it clean, `git -C /Users/strvmarv/source/total-recall/.claude/worktrees/measure-census checkout --detach <the commit under test>`. It is removed at the end of Task 6 with `git worktree remove` (never `--force`; it must be clean).

**Files:**
- Create (temporary, never committed): `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs`
- Modify (temporary): `tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs` (`GitTestEnvironment.TryRunGit`) and `src/TotalRecall.Infrastructure/GitSync/GitProcess.cs` (`GitProcess.RunAsync`, the one place the code under test starts git). The `src/` edit exists only while the census runs and is reverted in Step 5; it is never committed.
- Create (outside the repo): `$SCRATCH/measure/census.patch`, `$SCRATCH/measure/summarize.py`, `$SCRATCH/measure/census-before.csv`, `$SCRATCH/measure/gate.txt`

**Interfaces:**
- Produces: `gate.txt` with one line `setup=<n> assertion=<n> code=<n> setupShare=<0..1>`; `helpers.txt` listing the setup processes per helper (`<Type>.<Method> <count> <share of all processes>`), largest first; and `census-before.csv` with columns `test,bucket,helper,verb,count`. Task 3 reads `setupShare`; Task 4 reads `helpers.txt`; Task 6 puts all three in the pull request.

- [ ] **Step 1: Prepare the worktree**

Create the `measure-census` worktree as above, then in it run `mkdir -p $SCRATCH/measure && npm ci --ignore-scripts && { [ -f models/bge-small-en-v1.5/model.onnx ] || cp -R /Users/strvmarv/source/total-recall/models/bge-small-en-v1.5 models/; } && dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`. Expected: build succeeds (`models/` is git-ignored; if `model.onnx` or `tokenizer.json` is missing there, run `sh scripts/fetch-bge-small.sh` instead).

- [ ] **Step 2: Add the temporary census**

`internal static class GitSpawnCensus` in `GitSpawnCensus.cs`: `static readonly AsyncLocal<string?> Test`; `static void Note(string bucket, string helper, string verb)` adding 1 to a `ConcurrentDictionary<(string test, string bucket, string helper, string verb), int>`; an assembly attribute `CountGitPerTestAttribute : BeforeAfterTestAttribute` (`[assembly: CountGitPerTest]`) whose `Before(MethodInfo)` sets `Test` to `"<declaring type>.<method>"`; and a `ProcessExit` handler (registered in a static constructor) that writes every entry as a CSV row to the path in environment variable `TR_CENSUS_OUT`. xunit constructs the test class before it runs `Before`, so a rig built in a constructor sees `Test == null`: then use `"<outermost *Tests type on the stack>.ctor"`, or `"fixture:<outermost non-GitTestEnvironment type>"` when no `*Tests` type is on the stack, and add a sanity check to `summarize.py` that no row has an empty `test`.
Classification, in `TryRunGit` (the one start point of the test helpers): walk the stack outward from the caller. Pass-throughs are the methods `Git`, `CloneGit`, `CloneRef`, `Head`, `RunGit`, `TryRunGit` and `TryRunGitWithInput` (any type). A frame inside an async method is `MoveNext` on a `<Name>d__N` type: take `Name` as its method and the outermost declaring type as its type. The **helper** is the first frame, walking outward, whose outermost declaring type (strip nested and compiler-generated types such as `<Name>d__3`) is not `GitTestEnvironment` and whose method is not a pass-through, if that frame's type does not end in `Tests`; written `<Type>.<Method>`. When the walk reaches a type ending in `Tests` first (only pass-throughs lie between), or finds no frame, the helper is `direct`. The **bucket** is `setup` when the helper is a build method (the `PlumbingRepo` constructor, `Blob`, `Add`, `Remove`, `Commit`, `PushTo`; `BareRemote.Create` and the other `BareRemote` methods that write; the `*Rig` constructors and their `Put*`, `Join`, `Commit`, `Clone` methods), whatever the verb; for `direct` and any other helper it is decided by the git verb (`args[0]`): `assertion` for `rev-parse`, `ls-tree`, `ls-files`, `cat-file`, `show`, `log`, `diff`, `status`, `write-tree`, `count-objects`, `for-each-ref`, `config`; `setup` for any other verb (`update-ref`, `read-tree`, `fetch`, `commit-tree`, `init`, `clone`, `push`, `add`, `commit`, ...). Say this rule in the report, and say that starts outside `TryRunGit` and `GitProcess` (`DirectGit.Run` in `GitClientNetworkTests.cs`, the one `git --version` probe of `GitFactAttribute`) are not counted.
The `src/` assembly cannot reference the test project, so add to `GitProcess` a temporary `public static Action<string, string>? CensusHook;` and, in `GitProcess.RunAsync` just before the process starts, `CensusHook?.Invoke("code", <the command's verb: the argv starts with `-c`, `k=v` pairs, so skip each `-c` together with the argument after it>)`; the static constructor of `GitSpawnCensus` assigns `GitProcess.CensusHook = (bucket, verb) => Note(bucket, "GitProcess", verb)`, and a `[ModuleInitializer]` in `GitSpawnCensus.cs` touches `GitSpawnCensus` so that constructor runs. This covers every rig, with or without a recorder, and `SyncEnvironmentFactory`. Do not count in `RecordingGitProcess`, so nothing is counted twice.

- [ ] **Step 3: Save the patch and take the census**

The census runs in a Release build, whose JIT may inline the one-line pass-throughs and drop their frames, so run every census with `DOTNET_TieredCompilation=0 DOTNET_JITMinOpts=1` set and say so in the report. Run `git add -N tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs` and then `git diff > $SCRATCH/measure/census.patch` (the patch covers the new file and the two edits). Then `DOTNET_TieredCompilation=0 DOTNET_JITMinOpts=1 TR_CENSUS_OUT=$SCRATCH/measure/census-before.csv dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~TotalRecall.Infrastructure.Tests.GitSync"` in the background (about 10 minutes or more); wait for it. Expected: all tests pass and the CSV exists.

- [ ] **Step 4: Summarize and set the gate**

`$SCRATCH/measure/summarize.py <csv>` prints per-bucket totals, the share of each, the average per test, the ten most frequent verbs per bucket and the sanity check for empty test names; it writes `gate.txt` and `helpers.txt` as above. Expected: three bucket totals above zero and no empty test name.

- [ ] **Step 5: Remove the temporary changes**

`git apply -R $SCRATCH/measure/census.patch`, `git reset -q tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs` if the intent-to-add entry remains, delete `GitSpawnCensus.cs` if the file is still there, and confirm `git status --short` shows no change at all (nothing under `src/` in particular). Nothing from this task is committed.

---

### Task 2: The real git first on macOS (approach B)

**Files:**
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPath.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPathTests.cs`

**Interfaces:**
- Produces in namespace `TotalRecall.Infrastructure.Tests.GitSync`:
  - `internal static class RealGitPath`
  - `internal static string? Decide(bool isMacOs, string? pathVariable, Func<string?> xcrunGit, Func<string, bool> fileExists)`: returns the real git file to link, or `null` to leave `PATH` alone. It first checks `isMacOs`, a non-empty `pathVariable` and `GitExecutable.TryFind(pathVariable, windows: false) == "/usr/bin/git"`, and only then calls `xcrunGit()` (so a Mac with another first git never runs `xcrun`); it returns non-null only when that result is non-null, not `"/usr/bin/git"`, and `fileExists(result)`.
  - `internal static string Status { get; }`: one line naming the git in use, for example `git: /usr/bin/git (left alone: not macOS)` or `git: /var/.../tr-realgit-<guid>/usr/bin/git -> /Library/Developer/CommandLineTools/usr/bin/git`; `internal static string? Real { get; }` holds the target after ` -> ` (null when `PATH` was left alone).
  - `internal static void Cleanup(string tmp)`: see Step 3.
  - `[ModuleInitializer] internal static void Apply()`: runs `xcrun --find git` (null on a non-zero exit or any exception), calls `Decide` with the real inputs, links, verifies and sets `PATH`; never throws (a failure sets `Status` and leaves `PATH` alone).

- [ ] **Step 0: Prepare the feature worktree**

In the feature worktree run `npm ci --ignore-scripts && { [ -f models/bge-small-en-v1.5/model.onnx ] || cp -R /Users/strvmarv/source/total-recall/models/bge-small-en-v1.5 models/; } && dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`. Expected: build succeeds.

- [ ] **Step 1: Write the failing decision tests**

In `RealGitPathTests` (a plain xUnit class, no `Integration` trait), one `[Fact]` per row, each asserting `RealGitPath.Decide(...)`: `Stub_First_OnMac_ReturnsTheRealGit` (PATH `/usr/bin:/Library/Developer/CommandLineTools/usr/bin`, xcrun `() => "/Library/Developer/CommandLineTools/usr/bin/git"`, `fileExists` true: expect that path); `Xcrun_IsNotRun_WhenAnotherGitIsFirst` (the `xcrunGit` delegate throws if called); `OtherGitFirst_ReturnsNull` (a PATH built from two temp directories that each hold an empty file named `git`, so the first git found is not `/usr/bin/git`; runs on any machine); `NotMac_ReturnsNull`; `XcrunFailed_ReturnsNull` (`xcrunGit` returns null); `XcrunPointsAtTheStub_ReturnsNull` (`/usr/bin/git`); `XcrunFileMissing_ReturnsNull` (`fileExists` false); `EmptyPath_ReturnsNull`. `Stub_First_OnMac_ReturnsTheRealGit`, `XcrunFailed_ReturnsNull`, `XcrunPointsAtTheStub_ReturnsNull` and `XcrunFileMissing_ReturnsNull` use the literal PATH `/usr/bin:/Library/Developer/CommandLineTools/usr/bin` and need `/usr/bin/git` to exist (without it they would pass for the wrong reason), so each of those four is skipped when `!File.Exists("/usr/bin/git")`; xunit 2.9 has no runtime skip, so set `Skip` in a custom `FactAttribute` constructor, as `ShFactAttribute` does.

Add `Cleanup_RemovesThePrefix_AndLeavesTheLinkTargets`: build `<tmp>/usr/bin/git` and the `libexec`, `share`, `etc` links pointing at a sentinel directory (in its own temp directory) that holds a read-only file and a subdirectory, call `RealGitPath.Cleanup(<tmp>)`, and assert `<tmp>` is gone and the sentinel directory, its file, the file's read-only attribute and the subdirectory are unchanged; the test's `finally` clears the read-only attribute before it deletes the sentinel directory.

- [ ] **Step 2: Run them to see them fail**

Run `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~RealGitPathTests"`. Expected: compile error (type not defined).

- [ ] **Step 3: Implement `Decide`, then the module initializer**

`Decide` as specified above. `Apply`: `OperatingSystem.IsMacOS()`, `Environment.GetEnvironmentVariable("PATH")`, then `Decide` with an `xcrunGit` that runs `xcrun --find git` (`Process.Start`, 3 s limit, null on a non-zero exit or any exception); when `Decide` returns a path, create the prefix `<tmp>` = `Path.Combine(Path.GetTempPath(), "tr-realgit-" + Guid.NewGuid().ToString("N"))`, `File.CreateSymbolicLink(<tmp>/usr/bin/git, realGit)`, and link `<tmp>/usr/libexec`, `<tmp>/usr/share` and `<tmp>/usr/etc` (each only if it exists) to the same-named directories under `Path.GetDirectoryName(Path.GetDirectoryName(realGit))`; run `<tmp>/usr/bin/git --version` (exit 0) and `--exec-path` (an existing directory with at least one entry); on any failure delete `<tmp>` and leave `PATH` alone; otherwise set `PATH` to `<tmp>/usr/bin` + `:` + the old value and register `AppDomain.CurrentDomain.ProcessExit` to delete `<tmp>` using `Cleanup` (below), on the failure path as well. Set `Status` on every path.
Cleanup is one path: `internal static void Cleanup(string tmp)` removes each of `<tmp>/usr/bin/git`, `<tmp>/usr/libexec`, `<tmp>/usr/share` and `<tmp>/usr/etc` with `File.Delete` (an unlink: it removes the link and never touches its target), and only then `Directory.Delete(tmp, true)` on the tree that now holds no link. It is best-effort: it returns at once when `<tmp>` does not exist (a partly built prefix on the failure path) and wraps each unlink and the final delete in try/catch, so it never throws. It never calls `GitTestEnvironment.ForceDelete` or any recursive walk while a link exists, because those would follow the links into the real toolchain.

- [ ] **Step 4: Add the visible report and the integration test**

In `RealGitPathTests`: a test method `ActiveGit_ReportsWhichGitIsFirst` with a custom `FactAttribute` subclass `ActiveGitFactAttribute` whose constructor sets `DisplayName` to `"ActiveGit [" + RealGitPath.Status + "]"` and `Skip` as `GitFactAttribute` does (the display name carries a per-run directory name, so that one line always differs in a `--list-tests` diff), writing `RealGitPath.Status` and `GitExecutable.TryFind()` to `ITestOutputHelper` and asserting only that `GitExecutable.TryFind()` is not null when git is installed (skipped otherwise with the `GitFact` reason). A second test `OnAMacWithTheStub_TheFirstGitIsTheRealOne`, whose attribute constructor sets `Skip` unless `RealGitPath.Status` contains `->`: assert `GitExecutable.TryFind()` starts with the temp prefix, that `<found> --version` equals `<RealGitPath.Real> --version`, and that `git init`, a commit and a `git clone` of a one-file repository made with `<found>` in a temp directory (with `GitTestEnvironment` for the configuration) succeed.

- [ ] **Step 5: Run the tests and the discovery tests**

Run `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~RealGitPathTests|FullyQualifiedName~GitProcessTests|FullyQualifiedName~GitTestSupportTests"`. Expected: all pass; on this Mac the `ActiveGit` test name shows the symlink in the output at `--logger "console;verbosity=normal"`.

- [ ] **Step 6: Commit**

```bash
git add tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPath.cs tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPathTests.cs
git commit -m "test: put the real git ahead of Apple's stub in the Infrastructure tests (#213)"
```

---

### Task 3: Cheaper test repositories, `PlumbingRepo` (approach A), only if the gate says so

**Gate:** read `$SCRATCH/measure/gate.txt`. If `setupShare` is under 0.20, skip Tasks 3 and 4, record "A skipped: setup is <share>" in `$SCRATCH/measure/skipped-A.txt`, and go to Task 5. (If Task 5 later misses the bar and `setupShare` is above 0.05, return here and apply A anyway.) If `PlumbingRepo` (its methods in `helpers.txt` summed) is not among the first three types by setup count, skip Step 1, 2, 4 and 6 of this task: do Step 3 (the counter and the input variant, which Task 4 also needs), commit it with `git commit -m "test: count the git processes a test helper starts (#213)"`, and start Task 4 at Step 2 with the top helper of `helpers.txt` (the first pass reads `helpers.txt`; later passes read `helpers-after-<n>.txt`).

**Files:**
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitClientTreeTests.cs` (the `PlumbingRepo` class at its top)
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs` (`GitTestEnvironment`)
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/PlumbingRepoBatchTests.cs`

**Interfaces:**
- Consumes: `GitTestEnvironment.RunGit` and `TryRunGit` (unchanged signatures).
- Produces: in `GitTestEnvironment`, `internal (int ExitCode, string Output, string Error) TryRunGitWithInput(string workingDirectory, byte[] input, params string[] args)` (the same environment as `TryRunGit`, input written to standard input), and `internal int Spawned { get; }` (the number of git processes the environment started, incremented with `Interlocked` only in `TryRunGitWithInput`, which `RunGit` and `TryRunGit` reach). In `PlumbingRepo`, the public API is unchanged (`Git`, `WorkDir`, `Env`, `Blob`, `Add`, `Commit`, `Remove`, `PushTo`, `Dispose`) and behaves as before; only the process count changes.

- [ ] **Step 1: Write the failing tests**

In `PlumbingRepoBatchTests` (`[GitFact]`): `Commit_OfFiftyFiles_StartsAConstantNumberOfProcesses` (stage 50 `Blob`+`Add` pairs, record `Env.Spawned`, `Commit`, assert the difference is at most 6); `Blob_ReturnsGitsOwnSha` (compare with `git hash-object` on the same bytes); `TheCommittedTree_HoldsEveryMode` (stage a normal file, a `100755` file, a `120000` symlink blob, a `160000` gitlink with `new string('7', 40)`, a 1 MiB + 1 byte blob; after `Commit`, `git ls-tree -r HEAD` lists exactly those five entries with those modes and shas, and `git ls-files -s` agrees with it); `Remove_DropsTheEntryInTheNextCommit`; `ABlobNeverCommitted_IsStillThere_AfterAGitCall` (`Blob(bytes)` then `Git("cat-file", "-e", sha)` exits 0); `TheIndexStaysReal_AfterABatchedCommit` (after `Commit`, `Git("write-tree")` equals the commit's tree; after `Git("read-tree", commit)` and another `Add` + `Commit`, the new commit's parent is the previous commit and its tree has both entries).

- [ ] **Step 2: Run them to see them fail**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~PlumbingRepoBatchTests"`. Expected: compile error or FAIL on the process count.

- [ ] **Step 3: Implement the counter and the input variant in `GitTestEnvironment`**

`Spawned` and `TryRunGitWithInput` as above; `TryRunGit` delegates to it with empty input and closes standard input as it does now, so `TryRunGitWithInput` is the one place a test helper starts git.

- [ ] **Step 4: Implement the batching in `PlumbingRepo`**

`Blob(byte[])` computes the sha in-process (SHA-1 of `"blob " + length + "\0" + bytes`), keeps the bytes in a pending list and returns the sha. `Add` and `Remove` append to a pending list of index changes. A private `Flush()` runs when anything is pending: one `hash-object -w --stdin-paths` over temp files (one path per line; the output shas must equal the predicted ones, else throw `InvalidOperationException`), then one `update-index -z --add --index-info` whose records are `<mode> <sha>\t<path>\0` (mode `0` and the zero sha for a removal). `Git(...)` calls `Flush()` first and forgets the cached head; so does the `WorkDir` getter (not `Env`, so reading `Env.Spawned` never causes a flush); a flush failure is rethrown at that call with the path or sha of the pending change in the message, since it surfaces later than the `Blob` or `Add` that caused it; `Commit` calls `Flush()`, then `write-tree`, `commit-tree` (the parent from the cached head, else one `rev-parse --verify --quiet HEAD`) and `update-ref`, caching the new head. The public `Blob`-then-`Add` pairing in existing callers must keep working unchanged.

- [ ] **Step 5: Run the new tests, then the whole GitSync namespace**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~PlumbingRepoBatchTests"` first (expected: pass), then once `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~TotalRecall.Infrastructure.Tests.GitSync"` in the background (about 10 minutes or more). Expected: all pass.

- [ ] **Step 6: Commit**

```bash
git add tests/TotalRecall.Infrastructure.Tests/GitSync/GitClientTreeTests.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs tests/TotalRecall.Infrastructure.Tests/GitSync/PlumbingRepoBatchTests.cs
git commit -m "test: build the source repositories of the git sync tests with fewer processes (#213)"
```

---

### Task 4: Re-measure and continue down the helper list (approach A, loop)

**Files:**
- Modify: the helper at the top of `helpers.txt` that this loop reaches (expected first: `BareRemote.Create` in `GitTestSupport.cs`, then the `*Rig` constructors), each with a new `[GitFact]` test beside its existing tests
- Create (outside the repo): `$SCRATCH/measure/census-after-<n>.csv`, `$SCRATCH/measure/helpers-after-<n>.txt`

**Interfaces:**
- Consumes: Task 3's `GitTestEnvironment.Spawned` and `TryRunGitWithInput`; `helpers.txt`.
- Produces: `helpers-after-<n>.txt` (same format as `helpers.txt`) after each pass; the loop ends when the remaining setup is under 5% of all processes or no helper is left that can be made cheaper without removing real git.

- [ ] **Step 1: Re-measure**

In the `measure-census` worktree (Task 1, Where), check out the commit under test, re-create the census edits by hand following Task 1 Step 2 exactly, except that in `GitTestEnvironment` the `Note` call goes in `TryRunGitWithInput` when it exists (Task 3 Step 3 ran) and else in `TryRunGit`; save the result as `$SCRATCH/measure/census-after.patch`. Run the GitSync-namespace tests there with the Task 1 environment variables and `TR_CENSUS_OUT=$SCRATCH/measure/census-after-<n>.csv`, summarize into `gate-after-<n>.txt` and `helpers-after-<n>.txt`, then `git apply -R` the patch and confirm `git status --short` is clean. Expected: every test passes (this run is also the full-namespace check of the previous pass) and `setup` fell compared with `census-before.csv`.

- [ ] **Step 2: Decide**

If setup is under 5% of all processes, stop the loop. Otherwise take the helper at the top of `helpers-after-<n>.txt`.

- [ ] **Step 3: Write the failing test for that helper**

A `[GitFact]` that builds what the helper builds and asserts both the repository content (the same refs, trees, config values and files the helper's callers rely on, read with real `git`) and an upper bound on `Env.Spawned` below the current count.

- [ ] **Step 4: Make the helper cheaper**

Batch with the techniques of Task 3 or merge its calls (for example `git init` with `-b` and `--template=` instead of init plus config calls, one `git config` with several `-c`, one clone instead of init plus fetch), keeping real git and per-test directories. If the helper cannot get cheaper without removing real git or weakening what it proves, record it in `$SCRATCH/measure/not-reduced.txt` with the reason and take the next helper.

- [ ] **Step 5: Run the helper's callers, commit, and loop**

Run the new test and the classes that call the helper (`rg -l "<helper>" tests/TotalRecall.Infrastructure.Tests`, as `--filter` expressions); expected: all pass. The next pass's Step 1 runs the whole namespace; after the last pass run it once more in the feature worktree. Commit with `git commit -m "test: build <helper> with fewer git processes (#213)"` and return to Step 1.

---

### Task 5: Timing runs and the after-census (the orchestrating session runs the long parts)

**Files:**
- Create (outside the repo): `$SCRATCH/measure/alternate.sh`, `$SCRATCH/measure/results.csv`, `$SCRATCH/measure/census-after.csv`, `$SCRATCH/measure/tests-before.txt`, `$SCRATCH/measure/tests-after.txt`

**Interfaces:**
- Consumes: the commits of Tasks 2, 3 and 4 (only Task 2 if A was skipped).
- Produces: `results.csv` with columns `variant,run,wall_s,load_at_start,wait_s,passed,failed,skipped,git,failed_tests`; Task 6 turns it into the report.

- [ ] **Step 1: Make the before tree**

`git worktree add --detach /Users/strvmarv/source/total-recall/.claude/worktrees/measure-before $(git merge-base HEAD origin/main)` (the branch's base, so a moved `main` adds nothing to the before tree), then in it `npm ci --ignore-scripts`, copy `models/bge-small-en-v1.5` from the main checkout, and `dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`. Build the after tree the same way in the feature worktree. Expected: both build.

- [ ] **Step 2: List the tests of both trees**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build --list-tests` in each, each piped through `sort` and saved to `tests-before.txt` and `tests-after.txt`. Expected: `diff` shows no removed line; the added lines are exactly the tests of Tasks 2, 3 and 4, and the one `ActiveGit [...]` display name, which always differs by its directory name.

- [ ] **Step 3: Take the final after census**

Run the census of Task 4 Step 1 once more on the final commit (the `Note` call in `TryRunGitWithInput` when it exists, else `TryRunGit`), in the `measure-census` worktree (never in the feature worktree or `measure-before`, whose binaries are timed), with `TR_CENSUS_OUT=$SCRATCH/measure/census-after.csv`; summarize with `summarize.py`, then `git apply -R` the patch and confirm that worktree is clean. The bucket totals, the setup share and the per-test averages before and after go in the report.

- [ ] **Step 4: Rebuild the timed trees and check them**

In the feature worktree and in `measure-before` run `dotnet build tests/TotalRecall.Infrastructure.Tests -c Release` once more, and check that neither output directory holds the census (`grep -rl GitSpawnCensus` over both `bin/Release` trees finds nothing, and `grep -rl CensusHook` finds nothing in either `TotalRecall.Infrastructure.dll`; a plain `rg` skips binary files). Expected: no match.

- [ ] **Step 5: Write the runner**

`alternate.sh <runsPerSide>` (zsh): for run 1..N and each of before then after (swap the order every other round), wait until the one-minute load average from `sysctl -n vm.loadavg` is under 1.0 (poll every 30 s, give up after 30 minutes with a message and a non-zero exit so the owner is asked), record the wait and the load, then time `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build --logger "console;verbosity=normal"` in that variant's worktree with `date +%s` before and after; append one row to `results.csv` with the counts from the `Passed!`/`Failed!` summary line, the names of any failed tests, and the git in use (the text inside `ActiveGit [...]` for after; the first `git` on `PATH` for before).

- [ ] **Step 6: Run 3 per side, then extend if needed**

Run `alternate.sh 3` in the background and wait for it (about 1.5 to 2.5 hours). If the slowest after is not below the fastest before, run `alternate.sh` for two more rounds (5 per side at most). Expected: `results.csv` has the rows; after-runs pass except possibly a timing test, which is listed with its load average.

- [ ] **Step 7: Judge the bar**

Compute the medians per side and the percentage difference. If after is not at least 25% below before: if A was skipped and the gate's `setupShare` is above 0.05, return to Task 3 and apply A (then Task 4), then rerun Steps 2 to 6; otherwise stop adding changes and carry the result to Task 6 unchanged.

---

### Task 6: Contributor note and the report

**Files:**
- Modify: `CONTRIBUTING.md` (the "Running Tests" section)
- Create (outside the repo): `$SCRATCH/measure/report.md`

**Interfaces:**
- Consumes: `results.csv`, `census-before.csv`, `census-after.csv`, `gate.txt`, `helpers.txt`, `not-reduced.txt` and `skipped-A.txt` if present, `tests-before.txt` and `tests-after.txt`.
- Produces: the text the pull request body carries.

- [ ] **Step 1: Write the note**

In "Running Tests", after the project-filter example, add one short paragraph: the Infrastructure test project is process-heavy (git sync tests start many `git` processes); on macOS its tests use the real git behind Apple's `/usr/bin/git` stub when the stub is the first `git` on `PATH`; run `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ActiveGit" --logger "console;verbosity=normal"` to see which git a run used.

- [ ] **Step 2: Write the report**

`report.md` holds: the process counts per bucket before and after, and the setup per helper (with the classification rule of Task 1 Step 2, and the note that git's own child processes were not traced); the table of every run (variant, wall time, load average, wait, git); both medians and the percentage; whether the spreads overlapped and what that did; what likely caused the run-to-run spread; the timing tests that failed, if any, with their load averages; whether A was applied or skipped and why, which helpers it covered and any recorded in `not-reduced.txt`; the test-list diff result; and, if the 25% was missed, what the measurement showed and what would be needed (likely fewer git calls in the sync code).

- [ ] **Step 3: Remove the measuring worktrees**

`git worktree remove /Users/strvmarv/source/total-recall/.claude/worktrees/measure-census` and `git worktree remove /Users/strvmarv/source/total-recall/.claude/worktrees/measure-before` (never `--force`; if git refuses, keep the worktree and say so in the report).

- [ ] **Step 4: Check the change is test code and documentation only**

Run `git diff --stat origin/main...HEAD`. Expected: only `tests/TotalRecall.Infrastructure.Tests/**`, `CONTRIBUTING.md` and `docs/superpowers/**`.

- [ ] **Step 5: Commit**

```bash
git add CONTRIBUTING.md
git commit -m "docs: say which git the Infrastructure tests use and how to see it (#213)"
```

---

### Task 7: The opt-in gate for the sync tests that start git (approach E)

**Files:**
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncOptIn.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncOptInTests.cs`
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs` (`GitFactAttribute`, `GitShFactAttribute`, `NonRootShFactAttribute` when `RequiresGit`), `tests/TotalRecall.Infrastructure.Tests/GitSync/PullTestSupport.cs` (`GitTheoryAttribute`), and each test class the Step 5 count shows starting git through a plain `[Fact]`/`[Theory]` or a raw `Process.Start` (its attribute becomes the gating one, nothing else in the test changes).
- Create (outside the repo): `$SCRATCH/measure/gitshim/git`, `$SCRATCH/measure/shim-count.sh`, `$SCRATCH/measure/optin-on.count`, `$SCRATCH/measure/optin-off.count`

**Interfaces:**
- Produces: `internal static class GitSyncOptIn` with `const string Variable = "TR_GITSYNC_TESTS"`, `const string Reason = "Git sync tests are opt-in on a local run: set TR_GITSYNC_TESTS=1 (they always run when CI is set)."`, `static bool IsTrue(string? value)` (not empty after trimming and not `0` or `false`, any case), `static bool Enabled(string? optIn, string? ci)` (either is true), `static bool Enabled()` (reads the two environment variables), `static string? Gate(bool enabled, Func<string?> platformReason)` which returns `Reason` without calling `platformReason` when `enabled` is false, else `platformReason()`, and `static string? Gate(Func<string?> platformReason)` which is `Gate(Enabled(), platformReason)`.
- Consumes: the existing `GitFactAttribute.ComputeReason()` (the platform reason: git missing, no `sh`).

- [ ] **Step 1: Write the failing tests** in `GitSyncOptInTests.cs`: a theory for `IsTrue` (`null`, `""`, `" "`, `"0"`, `"false"`, `"FALSE"`, `" False "` are false; `"1"`, `"true"`, `"True"`, `"yes"`, `"off"`, `"no"` are true); a theory for `Enabled(optIn, ci)` (both null false; `("1", null)` true; `(null, "true")` true; `("0", "false")` false; `("0", "true")` true; `("false", "1")` true); a test that `Gate` with `enabled` false returns `Reason` and never calls a probe that throws (use `Gate` through an overload `Gate(bool enabled, Func<string?> platformReason)` that `Gate(Func)` delegates to); a test that with it true `Gate` returns the probe's result (`null` and `"no sh"`); and, for each of `GitFactAttribute`, `GitTheoryAttribute`, `GitShFactAttribute` and `NonRootShFactAttribute { RequiresGit = true }`, a test that its `Skip` equals `GitSyncOptIn.Reason` when `!GitSyncOptIn.Enabled()` (the opt-in reason takes precedence over any platform reason, including on Windows or as root) and, when enabled, is what the attribute reported before (null where git and `sh` exist), so each holds in both modes. A `NonRootShFact` without `RequiresGit` keeps its old skip. These tests start no git and are not gated.

- [ ] **Step 2: Run them to see them fail** (`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~GitSyncOptInTests"`). Expected: compile error, `GitSyncOptIn` missing.

- [ ] **Step 3: Implement `GitSyncOptIn`** as above (pure, no I/O except reading the two variables in `Enabled()`).

- [ ] **Step 4: Gate the attributes.** In each of the four attributes the skip is `GitSyncOptIn.Gate(() => <the existing platform reason>)`, so with the opt-in off `ComputeReason()` (which runs `git --version` today for `GitShFact`, `GitTheory` and `NonRootShFact(RequiresGit)`) is never reached; a `NonRootShFact` without `RequiresGit` is not a git test and is not gated. `ActiveGitFactAttribute` (`RealGitPathTests.cs`) stays outside the opt-in but must not probe git to decide its skip either: its `Skip` is set only when `GitExecutable.TryFind()` finds no git, with no call to `ComputeReason()` (and so no `git --version` process at discovery); no attribute reaches `ComputeReason()` unless `GitSyncOptIn.Enabled()` holds (`ActiveGit` does only a `TryFind()` lookup). For `NonRootShFact { RequiresGit = true }` the setter assigns `Skip = GitSyncOptIn.Gate(() => Skip ?? GitFactAttribute.ComputeReason())` when the value is true, so the opt-in reason wins over the platform reasons. Run `GitSyncOptInTests`, `GitProcessTests` and `RealGitPathTests` once with `TR_GITSYNC_TESTS=1` and once with `env -u CI -u TR_GITSYNC_TESTS`. Expected: all pass in both; `ActiveGit` runs in both.

- [ ] **Step 5: Count every git start, opt-in on and off.** Write `$SCRATCH/measure/gitshim/git`, an executable `sh` script that appends one line to `$GITSHIM_LOG` with a single `printf '%s\t%s\n' "$PWD" "$*" >> "$GITSHIM_LOG"` (one atomic append) and then `exec "$GITSHIM_REAL" "$@"` (so the real git is not counted twice), and `shim-count.sh <on|off>` that runs `PATH=$SCRATCH/measure/gitshim:$PATH GITSHIM_REAL=$(xcrun --find git) GITSHIM_LOG=<file> dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build` in the feature worktree, with `TR_GITSYNC_TESTS=1` for `on` and `env -u CI -u TR_GITSYNC_TESTS` for `off`, and writes the line count to `optin-<mode>.count` (the shim is first on `PATH`, so the macOS step of Task 2 does nothing in these two runs; both runs are counted the same way). The orchestrating session runs both (the `on` run is about 15 to 25 minutes). Expected: every test passes (a timing test that fails only because of the shim's extra `sh` start does not invalidate the count; rerun it alone and say so); `off` is under 5% of `on`; and the `off` log holds no line whose arguments are exactly `--version` (no probe started to decide a skip). If it is not, find the offenders from the `off` log (each line has the working directory: the temporary-directory prefixes `tr-pull-`, `tr-githome-`, `tr-bare-` and the like name the rig and so the test class; where a line is not enough, run the `off` mode per top-level folder and class), and switch each offender to its gating attribute: a plain `[Fact]` to `[GitFact]`, a plain `[Theory]` to `[GitTheory]`, a `[ShFact]` that starts real git to `[GitShFact]`, a `[LoopbackFact]` or a `[NonRootShFact]` that starts real git to a gating variant of it (the same attribute with `GitSyncOptIn.Gate` around its reason); a test that merely runs a fake git script stays as it is; then count again; keep one small discovery smoke test ungated. Record in `$SCRATCH/measure/optin-offenders.txt` each class changed and why; if it still does not get under 5%, stop and report the count and what starts the processes.

- [ ] **Step 6: Run the gated classes with the opt-in on and off, and commit.** `TR_GITSYNC_TESTS=1` over every class Step 5 changed and over `PanelSyncReaderTests` (expected: pass, none skipped for the opt-in); then the same filter with the opt-in off (expected: those tests are listed as Skipped with `Reason`, the rest pass). Commit `git add` of the files changed with `git commit -m "test: make the git sync tests that start git opt-in on a local run (#213)"`.

---

### Task 8: CI, the `/develop` verify and the notes

**Files:**
- Modify: `.github/workflows/dotnet-ci.yml` (the `dotnet test` step, line near 68: add `env:` with `TR_GITSYNC_TESTS: "1"`), `.github/develop.md` (the verify block that runs `dotnet test src/TotalRecall.sln --filter "Category!=Integration"` becomes `TR_GITSYNC_TESTS=1 dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, inside the same block: the number of blocks stays 5), `skills/develop/scripts/profile.test.js` (lines near 167 and 204 pin that block's exact text), `CONTRIBUTING.md` (Running Tests, including the paragraph Task 6 added, the quick-start commands near line 24 and 350, and the pull request checklist near line 424), `docs/building.md` (line near 19), `AGENTS.md` (Key Commands, in `sh` form and PowerShell form `$env:TR_GITSYNC_TESTS = "1"`).

**Interfaces:**
- Consumes: Task 7's variable name `TR_GITSYNC_TESTS`, its rule (true unless empty, `0` or `false`) and its skip reason text.

- [ ] **Step 1: Pin the verify text first.** In `profile.test.js` change the two pinned lines to the new block text; run `node --test skills/develop/scripts/profile.test.js`. Expected: FAIL (the profile still has the old text).

- [ ] **Step 2: Change `.github/develop.md` and the workflow**; rerun the test. Expected: PASS; `npm run test:shim` passes. Check with `grep -n TR_GITSYNC_TESTS .github/workflows/dotnet-ci.yml .github/develop.md`.

- [ ] **Step 3: Find every other place that tells a reader how to run the .NET tests.** `rg -n "dotnet test" --glob '!docs/superpowers/**' --glob '!CHANGELOG.md' --glob '!node_modules/**' --glob '!.superpowers/**'`; for each hit that a contributor or agent would follow to verify a change to git sync code, add one sentence with the switch (the files named above are the known ones; add any other hit, and list in `$SCRATCH/measure/places.txt` each hit and what was decided, including `release.yml` and the scripts that need no change).

- [ ] **Step 4: Write the notes.** Each says: the git sync tests that start git are skipped on a local run unless `TR_GITSYNC_TESTS=1` is set (they always run when `CI` is set and in the `/develop` verify); a change to git sync code must be tested with it on, in `sh` form (`TR_GITSYNC_TESTS=1 dotnet test ...`) and, in `AGENTS.md` and `docs/building.md`, PowerShell form; a test that starts git must carry `[GitFact]`/`[GitTheory]` so it is gated. `ActiveGit` still names the git (keep the Task 6 sentence).

- [ ] **Step 5: Commit** in two commits: `git add .github skills/develop/scripts/profile.test.js && git commit -m "ci: run the git sync tests in CI and in the develop verify with TR_GITSYNC_TESTS (#213)"`, then `git add CONTRIBUTING.md docs/building.md AGENTS.md && git commit -m "docs: say how to switch the git sync tests on locally (#213)"`.

---

### Task 9: Measure the default local run and update the report (the orchestrating session runs the long parts)

**Files:**
- Create (outside the repo): `$SCRATCH/measure/results-optin-off.csv`, an updated `$SCRATCH/measure/alternate.sh` (a `MODE=off|on` variable), the refreshed `$SCRATCH/measure/report.md`
- Modify: nothing in the repository.

**Interfaces:**
- Consumes: Tasks 7 and 8 committed; `$SCRATCH/measure/optin-on.count` and `optin-off.count`; the earlier `results.csv` (the opt-in-free tree's full runs); `report.md`.
- Produces: the report text for the pull request.

- [ ] **Step 1: Recreate `measure-before`** at the branch base (`git worktree add --detach .../measure-before $(git merge-base HEAD origin/main)`, `npm ci --ignore-scripts`, copy the model, `dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`), and rebuild the feature worktree. Check no census code is in either build (`grep -rl GitSpawnCensus` and `CensusHook` find nothing).

- [ ] **Step 2: Test lists.** `dotnet test ... --no-build --list-tests | sort` in both trees (headers stripped as in Task 5): the after list holds every before test (a random-GUID theory name aside) and only added tests. Then a run of the after tree with the opt-in off and the console logger at normal verbosity: count the Skipped tests and group them by reason (the opt-in `Reason` versus platform reasons); with `TR_GITSYNC_TESTS=1` the same grouping must show no opt-in skip (Step 3b provides it).

- [ ] **Step 3: Time the default local run.** The runner is `alternate.sh <runsPerSide> <maxLoad>` with `MODE=off`, which runs `dotnet test --no-build` in both trees with `env -u CI -u TR_GITSYNC_TESTS`, alternating, under `caffeinate -i`, logging dotnet's own "Total time" next to the wall time (the Mac sleeps during long runs, which makes wall time unusable). The load ceiling the owner chose earlier is 3.5; if the load never falls under it for 30 minutes, ask the owner. Run 3 per side; if the slowest after is not below the fastest before, two more rounds (5 per side at most). Expected: every after test that runs passes; the opt-in-skipped tests are the only difference in the test counts.

- [ ] **Step 3b: Run the after tree with the opt-in on.** Without the shim: `TR_GITSYNC_TESTS=1 caffeinate -i dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build --logger "console;verbosity=normal"` in the feature worktree, at the load ceiling above, once at least (the `MODE=on` of the runner, alternating with the before tree, if time allows). Save the log; record the wall time, dotnet's own total time, the load at the start and the git used (`ActiveGit [...]`). Derive from the log the pass/fail counts and a table of every Skipped test by reason (expected: platform reasons only, no opt-in reason). Expected: every test passes.

- [ ] **Step 4: Update `report.md`.** The headline states the default local run result against the 25% bar, with the table of every run (test time, wall time, load, wait, git) and the median; below it the full run with the opt-in on: the run of Step 3b (time, load, git, passed, skipped by reason) and, as history, the 5-per-side table of the tree before the gate (A and B only) already recorded; then the shim counts (`optin-on.count`, `optin-off.count`, the share), the skips of the opt-in-on run by reason, the offenders list, and the deferred minors. If the 25% bar is missed, the report says what the measurement showed.

- [ ] **Step 5: Remove `measure-before`** (`git worktree remove`, never `--force`; keep it and say so if git refuses), and check `git diff --stat origin/main...HEAD` lists only tests, the CI workflow, `.github/develop.md`, `profile.test.js`, the notes and `docs/superpowers/**`.
