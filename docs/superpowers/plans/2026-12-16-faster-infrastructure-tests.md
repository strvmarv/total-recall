# A shorter Infrastructure test run on macOS Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make a full run of `TotalRecall.Infrastructure.Tests` on macOS arm64 at least 25% shorter in wall time (median of alternating idle-machine runs), by measuring where git processes come from, making the test repositories cheaper to build, and making the tests use the real git behind Apple's stub.

**Architecture:** Test code only. A baseline census (uncommitted instrumentation, kept as a patch outside the repo) says how many git processes are setup, assertion/read and code under test, and which helper starts each setup process. Then a module initializer puts a `git` symlink to the real CommandLineTools git first on the test process's `PATH` (macOS, Apple stub only), `PlumbingRepo` stops starting two processes per file by batching blob writes and index updates, and the same treatment goes down the helper list until setup is under 5%. A runner script outside the repo times alternating before/after runs.

**Tech Stack:** C# / xUnit 2.9 on .NET 10, real `git` 2.28+, zsh on macOS, python3 for summaries.

**Spec:** `docs/superpowers/specs/2026-12-16-faster-infrastructure-tests-design.md` (read-only: never edit it). Issue #213.

**Scratch directory** (outside the repo; holds the census patch, scripts and results): `SCRATCH=/var/folders/20/7_5xcqrj4ls_1fb3_m7w6byr0000gn/T/develop-4WyMnH`, with `$SCRATCH/measure/` for this plan's files. Create `$SCRATCH/measure/` in Task 1.

## Global Constraints

- Test code only: changes live under `tests/TotalRecall.Infrastructure.Tests/` plus one note in `CONTRIBUTING.md`. `git diff --stat origin/main...HEAD` must list nothing under `src/` (the census of Tasks 1 and 4 edits `src/` temporarily and is always reverted, never committed).
- Every test keeps its own repositories, database and temporary directories; nothing mutable is shared between tests. Every git test still runs the real `git`.
- No test is removed, skipped, narrowed or weakened; no assertion, wait or timeout is removed or shortened. The only new tests are the ones this plan adds.
- `GitExecutable`, `GitProcessTests` and the hostile-configuration tests pass unchanged.
- B applies only on macOS, only when the first `git` on `PATH` is `/usr/bin/git`, only after `xcrun --find git` exits 0 with an existing file that is not `/usr/bin/git`, and only after that git, started from its place in the new directory, answers `--version` and names an existing, non-empty `--exec-path`; otherwise it changes nothing. Apple's git finds its helpers at `../libexec/git-core` relative to the binary as started, so a lone symlink fails (probed on this Mac); the new prefix is `<tmp>/usr/bin/git` (a symlink to the real git, the only entry in `bin`) with `<tmp>/usr/libexec`, `<tmp>/usr/share` and, if present, `<tmp>/usr/etc` linked to the real prefix's directories, and only `<tmp>/usr/bin` goes on `PATH`; never the whole tools directory.
- Thresholds are shares of the git process count (started by the test process through `GitTestEnvironment.TryRunGit` or `GitProcess`), not of wall time. A is applied when setup is at least 20% of the GitSync tests' total, until the remaining setup is under 5%.
- The bar: median wall time of at least 3 alternating `dotnet test --no-build` runs per side, after at least 25% below before; the spreads overlapping (slowest after not below fastest before) adds runs up to 5 per side and then the medians decide. Idle means one-minute load average under 1.0 at the start of each run.
- No AI attribution and no `Co-Authored-By` trailer in any commit; commit author is the configured `strvmarv`. Never force-push, never `git stash`, never delete user data.
- Shell is zsh on macOS (the PowerShell note in `AGENTS.md` does not apply).

## Review Focus

- A Mac whose first `git` is Homebrew's, or with no `xcrun`, or Linux/Windows: `PATH` is untouched and the tests run as before (Task 2 pins each).
- The linked git cannot find its helpers (`--exec-path` is not an existing non-empty directory), or cannot `init`/`clone`: `PATH` is untouched (Task 2).
- A test that blobs a file, never commits, then reads it with `Git("cat-file", sha)`: the blob exists (Task 3 flushes before any `Git` call).
- A test that moves the source repository with `update-ref`, `fetch`, `read-tree` or `write-tree` between batched commits: the next `Commit` sees the real ref and index (Task 3).
- A 1 MiB + 1 byte blob, a symlink entry (`120000`), a gitlink (`160000` with a sha that is no object) and an executable (`100755`) staged together: the committed tree is byte-identical to the unbatched result (Task 3).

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
