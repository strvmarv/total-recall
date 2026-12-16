# A shorter Infrastructure test run on macOS Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make a full run of `TotalRecall.Infrastructure.Tests` on macOS arm64 at least 25% shorter in wall time (median of alternating idle-machine runs), by measuring where git processes come from, making the test repositories cheaper to build, and making the tests use the real git behind Apple's stub.

**Architecture:** Test code only. A baseline census (uncommitted instrumentation, kept as a patch outside the repo) says how many git processes are setup, assertion/read and code under test. Then a module initializer puts a `git` symlink to the real CommandLineTools git first on the test process's `PATH` (macOS, Apple stub only), and `PlumbingRepo` stops starting two processes per file by batching blob writes and index updates. A runner script outside the repo times alternating before/after runs.

**Tech Stack:** C# / xUnit 2.9 on .NET 10, real `git` 2.28+, zsh on macOS, python3 for summaries.

**Spec:** `docs/superpowers/specs/2026-12-16-faster-infrastructure-tests-design.md` (read-only: never edit it). Issue #213.

**Scratch directory** (outside the repo; holds the census patch, scripts and results): `SCRATCH=/var/folders/20/7_5xcqrj4ls_1fb3_m7w6byr0000gn/T/develop-4WyMnH`, with `$SCRATCH/measure/` for this plan's files. Create `$SCRATCH/measure/` in Task 1.

## Global Constraints

- Test code only: changes live under `tests/TotalRecall.Infrastructure.Tests/` plus one note in `CONTRIBUTING.md`. `git diff --stat origin/main...HEAD` must list nothing under `src/`.
- Every test keeps its own repositories, database and temporary directories; nothing mutable is shared between tests. Every git test still runs the real `git`.
- No test is removed, skipped, narrowed or weakened; no assertion, wait or timeout is removed or shortened. The only new tests are the ones this plan adds.
- `GitExecutable`, `GitProcessTests` and the hostile-configuration tests pass unchanged.
- B applies only on macOS, only when the first `git` on `PATH` is `/usr/bin/git`, only after `xcrun --find git` exits 0 with an existing file that is not `/usr/bin/git`, and only after that git answers `--version` and `--exec-path` from its place in the new directory; otherwise it changes nothing. It adds a directory holding only a `git` symlink, never the whole tools directory.
- Thresholds are shares of the git process count (started by the test process through `GitTestEnvironment.TryRunGit` or `GitProcess`), not of wall time. A is applied when setup is at least 20% of the GitSync tests' total, until the remaining setup is under 5%.
- The bar: median wall time of at least 3 alternating `dotnet test --no-build` runs per side, after at least 25% below before; the spreads overlapping (slowest after not below fastest before) adds runs up to 5 per side and then the medians decide. Idle means one-minute load average under 1.0 at the start of each run.
- No AI attribution and no `Co-Authored-By` trailer in any commit; commit author is the configured `strvmarv`. Never force-push, never `git stash`, never delete user data.
- Shell is zsh on macOS (the PowerShell note in `AGENTS.md` does not apply).

## Review Focus

- A Mac whose first `git` is Homebrew's, or with no `xcrun`, or Linux/Windows: `PATH` is untouched and the tests run as before (Task 2 pins each).
- The symlinked git cannot find its helpers (`--exec-path` differs or is missing): `PATH` is untouched (Task 2).
- A test that blobs a file, never commits, then reads it with `Git("cat-file", sha)`: the blob exists (Task 3 flushes before any `Git` call).
- A test that moves the source repository with `update-ref`, `fetch`, `read-tree` or `write-tree` between batched commits: the next `Commit` sees the real ref and index (Task 3).
- A 1 MiB + 1 byte blob, a symlink entry (`120000`), a gitlink (`160000` with a sha that is no object) and an executable (`100755`) staged together: the committed tree is byte-identical to the unbatched result (Task 3).

---

### Task 1: Baseline census of git processes (uncommitted)

**Files:**
- Create (temporary, never committed): `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs`
- Modify (temporary): `tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs` (`GitTestEnvironment.TryRunGit`, `RecordingGitProcess.RunAsync`)
- Create (outside the repo): `$SCRATCH/measure/census.patch`, `$SCRATCH/measure/summarize.py`, `$SCRATCH/measure/census-before.csv`, `$SCRATCH/measure/gate.txt`

**Interfaces:**
- Produces: `gate.txt` with one line `setup=<n> assertion=<n> code=<n> setupShare=<0..1>`, and `census-before.csv` with columns `test,bucket,verb,count`. Task 3 reads `setupShare`; Task 5 puts both in the pull request.

- [ ] **Step 1: Prepare the worktree**

Run in the worktree: `mkdir -p $SCRATCH/measure && npm ci --ignore-scripts && cp -R /Users/strvmarv/source/total-recall/models/bge-small-en-v1.5 models/ && dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`. Expected: build succeeds (`models/` is git-ignored; if `model.onnx` or `tokenizer.json` is missing there, run `sh scripts/fetch-bge-small.sh` instead).

- [ ] **Step 2: Add the temporary census**

`internal static class GitSpawnCensus` in `GitSpawnCensus.cs`: `static readonly AsyncLocal<string?> Test`; `static void Note(string bucket, string verb)` adding 1 to a `ConcurrentDictionary<(string test, string bucket, string verb), int>`; an assembly attribute `CountGitPerTestAttribute : BeforeAfterTestAttribute` (`[assembly: CountGitPerTest]`) whose `Before(MethodInfo)` sets `Test` to `"<declaring type>.<method>"` and whose `After` does nothing; and a `ProcessExit` handler (registered in a static constructor) that writes every entry as a CSV row to the path in environment variable `TR_CENSUS_OUT`.
In `TryRunGit`, call `Note(bucket, args[0])` where bucket is `"assertion"` when the first stack frame outside `GitTestEnvironment` belongs to a type whose name ends in `Tests`, else `"setup"` (a helper that mixes both counts whole as `setup`; say so in the report). In `RecordingGitProcess.RunAsync`, call `Note("code", <the command's first argument after any leading -c options>)`.

- [ ] **Step 3: Save the patch and take the census**

Run `git diff > $SCRATCH/measure/census.patch` (the new file is untracked: run `git add -N tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs` first so the patch includes it). Then `TR_CENSUS_OUT=$SCRATCH/measure/census-before.csv dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~TotalRecall.Infrastructure.Tests.GitSync"` in the background (about 10 minutes or more); wait for it. Expected: all tests pass and the CSV exists.

- [ ] **Step 4: Summarize and set the gate**

`$SCRATCH/measure/summarize.py <csv>` prints per-bucket totals, the share of each, the average per test, and the ten most frequent verbs per bucket; it writes `gate.txt` as above. Expected: three bucket totals above zero.

- [ ] **Step 5: Remove the temporary changes**

`git apply -R $SCRATCH/measure/census.patch`, `git reset -q tests/TotalRecall.Infrastructure.Tests/GitSync/GitSpawnCensus.cs` if the intent-to-add entry remains, delete `GitSpawnCensus.cs` if the file is still there, and confirm `git status --short` shows no change outside `docs/`. Nothing from this task is committed.

---

### Task 2: The real git first on macOS (approach B)

**Files:**
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPath.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPathTests.cs`

**Interfaces:**
- Produces in namespace `TotalRecall.Infrastructure.Tests.GitSync`:
  - `internal static class RealGitPath`
  - `internal static string? Decide(bool isMacOs, string? pathVariable, string? xcrunGit, Func<string, bool> fileExists)`: returns the real git file to link, or `null` to leave `PATH` alone. Returns non-null only when `isMacOs`, `pathVariable` is non-empty, `GitExecutable.TryFind(pathVariable, windows: false)` equals `"/usr/bin/git"`, `xcrunGit` is non-null, not `"/usr/bin/git"`, and `fileExists(xcrunGit)`.
  - `internal static string Status { get; }`: one line naming the git in use, for example `git: /usr/bin/git (left alone: not macOS)` or `git: /var/.../tr-realgit-<guid>/git -> /Library/Developer/CommandLineTools/usr/bin/git`.
  - `[ModuleInitializer] internal static void Apply()`: runs `xcrun --find git` (null on a non-zero exit or any exception), calls `Decide` with the real inputs, links, verifies and sets `PATH`; never throws (a failure sets `Status` and leaves `PATH` alone).

- [ ] **Step 1: Write the failing decision tests**

In `RealGitPathTests` (a plain xUnit class, no `Integration` trait), one `[Fact]` per row, each asserting `RealGitPath.Decide(...)`: `Stub_First_OnMac_ReturnsTheRealGit` (PATH `/usr/bin:/Library/Developer/CommandLineTools/usr/bin`, xcrun `/Library/Developer/CommandLineTools/usr/bin/git`, `fileExists` true: expect that path); `OtherGitFirst_ReturnsNull` (a PATH built from two temp directories that each hold an empty file named `git`, so the first git found is not `/usr/bin/git`; runs on any machine); `NotMac_ReturnsNull`; `XcrunFailed_ReturnsNull` (`xcrunGit` null); `XcrunPointsAtTheStub_ReturnsNull` (`/usr/bin/git`); `XcrunFileMissing_ReturnsNull` (`fileExists` false); `EmptyPath_ReturnsNull`. The stub row and the three rows that follow it use the literal PATH `/usr/bin:/Library/Developer/CommandLineTools/usr/bin` and need `/usr/bin/git` to exist, so each of those four is skipped (with a reason) when `!File.Exists("/usr/bin/git")`.

- [ ] **Step 2: Run them to see them fail**

Run `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~RealGitPathTests"`. Expected: compile error (type not defined).

- [ ] **Step 3: Implement `Decide`, then the module initializer**

`Decide` as specified above. `Apply`: `OperatingSystem.IsMacOS()`, `Environment.GetEnvironmentVariable("PATH")`, then the xcrun run (`Process.Start`, 3 s limit); when `Decide` returns a path, create `Path.Combine(Path.GetTempPath(), "tr-realgit-" + Guid.NewGuid().ToString("N"))`, `File.CreateSymbolicLink(<dir>/git, realGit)`, run `<dir>/git --version` (exit 0) and compare `<dir>/git --exec-path` with `<realGit> --exec-path` (equal, non-empty, directory exists); on any mismatch delete the directory and leave `PATH` alone; otherwise set `PATH` to `<dir>` + `:` + the old value and register `AppDomain.CurrentDomain.ProcessExit` to delete the directory. Set `Status` on every path.

- [ ] **Step 4: Add the visible report and the integration test**

In `RealGitPathTests`: a `[Fact]` with a custom `FactAttribute` subclass `ActiveGitFactAttribute` whose `DisplayName` is `"ActiveGit [" + RealGitPath.Status + "]"`, writing `RealGitPath.Status` and `GitExecutable.TryFind()` to `ITestOutputHelper` and asserting only that `GitExecutable.TryFind()` is not null when git is installed (skipped otherwise with the `GitFact` reason). A second `[Fact]` `OnAMacWithTheStub_TheFirstGitIsTheRealOne`, skipped unless `Status` contains `->`: assert `GitExecutable.TryFind()` starts with the temp directory and that `<found> --version` equals `<real> --version`.

- [ ] **Step 5: Run the tests and the discovery tests**

Run `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~RealGitPathTests|FullyQualifiedName~GitProcessTests|FullyQualifiedName~GitTestSupportTests"`. Expected: all pass; on this Mac the `ActiveGit` test name shows the symlink in the output at `--logger "console;verbosity=normal"`.

- [ ] **Step 6: Commit**

```bash
git add tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPath.cs tests/TotalRecall.Infrastructure.Tests/GitSync/RealGitPathTests.cs
git commit -m "test: put the real git ahead of Apple's stub in the Infrastructure tests (#213)"
```

---

### Task 3: Cheaper test repositories (approach A), only if the gate says so

**Gate:** read `$SCRATCH/measure/gate.txt`. If `setupShare` is under 0.20, skip this task, record "A skipped: setup is <share>" in `$SCRATCH/measure/skipped-A.txt`, and go to Task 4. (If Task 4 later misses the bar and `setupShare` is above 0.05, return here and apply it anyway.)

**Files:**
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitClientTreeTests.cs` (the `PlumbingRepo` class at its top)
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs` (`GitTestEnvironment`)
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/PlumbingRepoBatchTests.cs`

**Interfaces:**
- Consumes: `GitTestEnvironment.RunGit` and `TryRunGit` (unchanged signatures).
- Produces: in `GitTestEnvironment`, `internal (int ExitCode, string Output, string Error) TryRunGitWithInput(string workingDirectory, byte[] input, params string[] args)` (the same environment as `TryRunGit`, input written to standard input), and `internal int Spawned { get; }` (the number of git processes `RunGit`, `TryRunGit` and `TryRunGitWithInput` started, via `Interlocked`). In `PlumbingRepo`, the public API is unchanged (`Git`, `WorkDir`, `Env`, `Blob`, `Add`, `Commit`, `Remove`, `PushTo`, `Dispose`) and behaves as before; only the process count changes.

- [ ] **Step 1: Write the failing tests**

In `PlumbingRepoBatchTests` (`[GitFact]`): `Commit_OfFiftyFiles_StartsAConstantNumberOfProcesses` (stage 50 `Blob`+`Add` pairs, record `Env.Spawned`, `Commit`, assert the difference is at most 6); `Blob_ReturnsGitsOwnSha` (compare with `git hash-object` on the same bytes); `TheCommittedTree_HoldsEveryMode` (stage a normal file, a `100755` file, a `120000` symlink blob, a `160000` gitlink with `new string('7', 40)`, a 1 MiB + 1 byte blob; after `Commit`, `git ls-tree -r HEAD` lists exactly those five entries with those modes and shas, and `git ls-files -s` agrees with it); `Remove_DropsTheEntryInTheNextCommit`; `ABlobNeverCommitted_IsStillThere_AfterAGitCall` (`Blob(bytes)` then `Git("cat-file", "-e", sha)` exits 0); `TheIndexStaysReal_AfterABatchedCommit` (after `Commit`, `Git("write-tree")` equals the commit's tree; after `Git("read-tree", commit)` and another `Add` + `Commit`, the new commit's parent is the previous commit and its tree has both entries).

- [ ] **Step 2: Run them to see them fail**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~PlumbingRepoBatchTests"`. Expected: compile error or FAIL on the process count.

- [ ] **Step 3: Implement the counter and the input variant in `GitTestEnvironment`**

`Spawned` and `TryRunGitWithInput` as above; `TryRunGit` delegates to it with empty input and closes standard input as it does now.

- [ ] **Step 4: Implement the batching in `PlumbingRepo`**

`Blob(byte[])` computes the sha in-process (SHA-1 of `"blob " + length + "\0" + bytes`), keeps the bytes in a pending list and returns the sha. `Add` and `Remove` append to a pending list of index changes. A private `Flush()` runs when anything is pending: one `hash-object -w --stdin-paths` over temp files (one path per line; the output shas must equal the predicted ones, else throw `InvalidOperationException`), then one `update-index -z --add --index-info` whose records are `<mode> <sha>\t<path>\0` (mode `0` and the zero sha for a removal). `Git(...)` calls `Flush()` first and forgets the cached head; `Commit` calls `Flush()`, then `write-tree`, `commit-tree` (the parent from the cached head, else one `rev-parse --verify --quiet HEAD`) and `update-ref`, caching the new head. The public `Blob`-then-`Add` pairing in existing callers must keep working unchanged.

- [ ] **Step 5: Run the new tests, then the classes that use `PlumbingRepo`**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --filter "FullyQualifiedName~PlumbingRepoBatchTests|FullyQualifiedName~GitClientTreeTests|FullyQualifiedName~RepoGuardIdentityTests|FullyQualifiedName~PullTreeTests|FullyQualifiedName~GitClientWriteTests|FullyQualifiedName~GitSyncFetcherTests|FullyQualifiedName~GitSyncApplierConvergenceTests|FullyQualifiedName~ReviewServiceCycleTests|FullyQualifiedName~GitSyncCycleDeletionTests"`. Expected: all pass.

- [ ] **Step 6: Commit**

```bash
git add tests/TotalRecall.Infrastructure.Tests/GitSync/GitClientTreeTests.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitTestSupport.cs tests/TotalRecall.Infrastructure.Tests/GitSync/PlumbingRepoBatchTests.cs
git commit -m "test: build the source repositories of the git sync tests with fewer processes (#213)"
```

---

### Task 4: Timing runs and the after-census (the orchestrating session runs the long parts)

**Files:**
- Create (outside the repo): `$SCRATCH/measure/alternate.sh`, `$SCRATCH/measure/results.csv`, `$SCRATCH/measure/census-after.csv`, `$SCRATCH/measure/tests-before.txt`, `$SCRATCH/measure/tests-after.txt`

**Interfaces:**
- Consumes: Task 1's `census.patch`; the commits of Tasks 2 and 3 (or only Task 2 if A was skipped).
- Produces: `results.csv` with columns `variant,run,wall_s,load_at_start,wait_s,passed,failed,skipped,git,failed_tests`; Task 5 turns it into the report.

- [ ] **Step 1: Make the before tree**

`git worktree add --detach .claude/worktrees/measure-before origin/main`, then in it `npm ci --ignore-scripts`, copy `models/bge-small-en-v1.5` from the main checkout, and `dotnet build tests/TotalRecall.Infrastructure.Tests -c Release`. Build the after tree the same way in the feature worktree. Expected: both build.

- [ ] **Step 2: List the tests of both trees**

`dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build --list-tests` in each, saved to `tests-before.txt` and `tests-after.txt`. Expected: `diff` shows no removed line; the added lines are exactly the tests of Tasks 2 and 3.

- [ ] **Step 3: Take the after census**

Apply `census.patch` to the feature worktree (`git apply`), build, run the same GitSync-namespace command as Task 1 with `TR_CENSUS_OUT=$SCRATCH/measure/census-after.csv`, summarize with `summarize.py`, then `git apply -R` and confirm `git status --short` is clean. The setup share and the per-test averages before and after go in the report.

- [ ] **Step 4: Write the runner**

`alternate.sh <runsPerSide>` (zsh): for run 1..N and each of before then after (swap the order every other round), wait until the one-minute load average from `sysctl -n vm.loadavg` is under 1.0 (poll every 30 s, give up after 30 minutes with a message and a non-zero exit so the owner is asked), record the wait and the load, then time `dotnet test tests/TotalRecall.Infrastructure.Tests -c Release --no-build --logger "console;verbosity=normal"` in that variant's worktree with `date +%s` before and after; append one row to `results.csv` with the counts from the `Passed!`/`Failed!` summary line, the names of any failed tests, and the git in use (the text inside `ActiveGit [...]` for after; the first `git` on `PATH` for before).

- [ ] **Step 5: Run 3 per side, then extend if needed**

Run `alternate.sh 3` in the background and wait for it (about 1.5 to 2.5 hours). If the slowest after is not below the fastest before, run `alternate.sh` for two more rounds (5 per side at most). Expected: `results.csv` has the rows; after-runs pass except possibly a timing test, which is listed with its load average.

- [ ] **Step 6: Judge the bar**

Compute the medians per side and the percentage difference. If after is not at least 25% below before: if A was skipped and the gate's `setupShare` is above 0.05, return to Task 3 and apply A, then rerun Steps 3 to 5; otherwise stop adding changes and carry the result to Task 5 unchanged.

---

### Task 5: Contributor note and the report

**Files:**
- Modify: `CONTRIBUTING.md` (the "Running Tests" section)
- Create (outside the repo): `$SCRATCH/measure/report.md`

**Interfaces:**
- Consumes: `results.csv`, `census-before.csv`, `census-after.csv`, `gate.txt`, `skipped-A.txt` if present, `tests-before.txt` and `tests-after.txt`.
- Produces: the text the pull request body carries.

- [ ] **Step 1: Write the note**

In "Running Tests", after the project-filter example, add one short paragraph: the Infrastructure test project is process-heavy (git sync tests start many `git` processes); on macOS its tests use the real git behind Apple's `/usr/bin/git` stub when the stub is the first `git` on `PATH`; run `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ActiveGit" --logger "console;verbosity=normal"` to see which git a run used.

- [ ] **Step 2: Write the report**

`report.md` holds: the process counts per bucket before and after (with the rule that mixed helpers count as setup, and that git's own child processes were not traced); the table of every run (variant, wall time, load average, wait, git); both medians and the percentage; whether the spreads overlapped and what that did; what likely caused the run-to-run spread; the timing tests that failed, if any, with their load averages; whether A was applied or skipped and why; the test-list diff result; and, if the 25% was missed, what the measurement showed and what would be needed (likely fewer git calls in the sync code).

- [ ] **Step 3: Check the change is test code and documentation only**

Run `git diff --stat origin/main...HEAD`. Expected: only `tests/TotalRecall.Infrastructure.Tests/**`, `CONTRIBUTING.md` and `docs/superpowers/**`.

- [ ] **Step 4: Commit**

```bash
git add CONTRIBUTING.md
git commit -m "docs: say which git the Infrastructure tests use and how to see it (#213)"
```
