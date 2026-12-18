# A shorter Infrastructure test run on macOS (design)

Issue: #213 (an investigation record; this spec turns it into a change).

## Intent and why

`TotalRecall.Infrastructure.Tests` takes 13 to 23 minutes on the owner's macOS arm64 machine (10 cores); every other
test project takes under a minute. The owner wants the wait and the CPU load gone, with **wall time first**: the full
run is the step before every pull request (`sh verify` in `.github/develop.md`, and by hand) and runs during everyday
development, and it also disturbs parallel sessions on the same machine. After the amendment below, the everyday local
run is what gets shorter; the verify run and CI keep running every sync test.

The investigation in #213 found where the time goes:

- The `GitSync` tests are 81 to 92% of summed test time and are process-heavy. `GitSyncApplierConvergenceTests` alone
  starts 6,070 git processes for 80 tests (76 per test), and most of its wall time is kernel time.
- Starting a process from .NET costs 7.3 ms (`/usr/bin/true`), 9.5 ms (the CommandLineTools `git`) or 15.8 ms (Apple's
  `/usr/bin/git` stub, which forwards to the real git). That one class ran 22% faster with the CommandLineTools
  directory first on `PATH` (141 s and 166 s against 199 s and 195 s).
- Not known: how the 76 processes per test split between building the test's repositories (setup) and the code under
  test. `PullRig` builds its remote with about ten plumbing calls (`init`, `hash-object`, `update-index`, `write-tree`,
  `rev-parse`, `commit-tree`, `update-ref`) and a `clone`; the recorder in `PullRig` sees only the client's calls, not
  these.
- A second cause, SQLite memory statistics, roughly halves the summed time of the tests outside `GitSync` but showed no
  wall-time gain. The change coincided with a failing speed test, `Guess_AcrossBothHosts_5000FilesEach_Under1Second`;
  since then #216 (closed) loosened the limits of such timing tests and that test is now
  `..._WithinTheBackstop`, so the failure no longer argues against the change, but the missing wall-time gain still
  does.

CI is not the target: the CI test job runs on `ubuntu-latest`, where process starts are cheap.

**Amendment (re-approval, 2026-12-17).** A and B were built and measured: they cut the git processes of the GitSync
tests by 10.6% (setup by 31%) but the full run's wall time did not change measurably (medians 1201 s and 1328 s over 5
runs per side, overlapping ranges), because 71% of the processes are started by the sync code under test. The owner
then decided to make the sync tests that start git **opt-in on a local run**, always on in CI, and switchable on by
hand when git sync code is being changed. That is approach E below; it replaces "no test is skipped" by "no test is
skipped because of the opt-in in CI or with the opt-in on, and a skipped test says why". The `/develop` profile is read from the default
branch, so this change's own pre-merge verify still skips the sync tests: the builder runs them by hand with the switch
on, and CI is the guard before merge.

## Goals

1. A full run of the Infrastructure test project on an idle macOS arm64 machine, with the opt-in off, is clearly
   shorter (the bar is under Acceptance).
2. Fewer git processes started per run, as the means; the process count is reported, the wall time is the bar.
3. The measurement that decides how far to go is part of the work and its result is in the pull request.
4. The everyday local run (opt-in off) is clearly shorter, and CI and the `/develop` verify still run every sync test.

## Non-goals

- Changing the shipped engine or any production code (`src/`). Reducing how many git calls the sync code makes is a
  separate ticket if the measurement points there (approach C below).
- Turning SQLite memory statistics off in the test assembly (approach D below): it showed no wall-time gain, so it is
  its own ticket if it is ever wanted.
- CI time on Linux, and the other test projects.
- `TranscriptReadSpeedTests.Reads_On100000Chunks_AnswerUnderOneSecond` (3 s alone, usually 236 to 246 s inside the full
  run): reported if it becomes the tail of the wall time, not fixed here.

## Anti-goals (a failure even if the number improves)

- A test removed, narrowed or weakened; an assertion dropped; a timeout or wait shortened to save time.
- A sync test skipped *because of the opt-in* in CI, in the `/develop` verify once this change is merged, or with the opt-in on; or skipped without
  a stated reason that names the switch (a hidden filter instead of a visible skip). (A test that skips by design for
  its platform, such as one that needs `sh`, `flock` or the Apple stub, still does, on Linux CI too.)
- A git test that no longer runs the real `git` (a mock or in-process stand-in replacing it).
- A change that works only on a machine with nothing else running, or that makes a test flaky in the full run.
- A macOS-only path that breaks, slows or changes the tests on Linux or Windows.
- A test that touches the developer's real git configuration, home directory or `PATH` outside the process.

## Constraints

- Test code (`tests/TotalRecall.Infrastructure.Tests`); notes in `CONTRIBUTING.md`, `docs/building.md` and
  `AGENTS.md`; one environment line in the CI workflow's test step; the verify command of `.github/develop.md` (the
  variable is set inside the existing `dotnet test` block, so the number of blocks stays 5) and the test that pins its
  text (`skills/develop/scripts/profile.test.js`). Nothing under `src/`.
- Every test still gets its own repositories, database and temporary directories: tests run in parallel, so nothing
  mutable is shared between them. A template that is copied per test is allowed; a repository that tests share is not.
- The set of tests is unchanged: `dotnet test --list-tests` names the same tests before and after. With the opt-in
  off, the sync tests that start git are reported as skipped (never removed from the list).
- The tests that exercise git discovery and selection (`GitExecutable`, `GitProcessTests`, `RealGitPathTests`) and the
  hostile-configuration tests keep passing unchanged, and stay outside the opt-in (they start few processes; the 5%
  bound below proves it).
- The standing repository rules apply (no AI attribution, no destructive git).

## Approaches considered

- **A. Cheaper test setup (test code).** Build the test remotes with fewer processes: batch plumbing calls
  (`update-index --index-info`, `hash-object --stdin-paths`), or build a template repository once and copy it per
  test. Real git stays everywhere. Gain is bounded by the share of setup in the process count, which is unmeasured.
- **B. The real git on macOS (test code).** Apple's `/usr/bin/git` is a stub that forwards to a real git; the
  CommandLineTools git is 6 ms cheaper per spawn. A step that runs once, at test-assembly load, makes the test
  process find that real git first, and does nothing otherwise. Cheap, and a no-op on the CI platform.
- **C. Fewer git calls in the production sync code.** Helps users too, but is a behaviour-sensitive change in a feature
  with many guards, and does not belong in a test-speed ticket.
- **D. SQLite memory statistics off in the test assembly.** Halves summed non-GitSync time, but no wall-time gain was
  shown.

- **E. Opt-in for the sync tests that start git (test code, one CI line, the verify command).** The sync tests that start
  git are skipped, with a stated reason, on a local run unless `TR_GITSYNC_TESTS` is set; they always run when `CI` is
  set; the CI workflow and the `/develop` verify set the variable, so a pull request is always verified with them.
  Cuts the local run most, at the price that a contributor who changes git sync code must remember to switch them on
  (the notes say so, and CI catches a miss before merge).

**Chosen (by the owner): A and B, with the measurement first.** C and D are out of scope. **E was added by the owner
after the measurement** (see the amendment above), in this scope: only the tests that start git (the `[GitFact]`,
`[GitTheory]`, `[GitShFact]` and `[NonRootShFact(RequiresGit = true)]` tests, wherever those attributes are used (the
GitSync folder and `Panel/PanelSyncReaderTests.cs`), and any plain test the census shows starting git), not the whole
namespace; the switch is an environment variable that also turns on automatically when `CI` is set.

## Decisions

Owner's: the choice above, and wall time first.

My calls (the builder may revise them with a reason; the owner can change them at sign-off):

- **Measurement first.** Before changing anything, count git processes per test, in three buckets: setup (the test's
  own repository building), assertions and reads (the test inspecting a repository it built), and the code under test
  (calls the sync code makes). "A git process" means one started by the test process, through
  `GitTestEnvironment.TryRunGit` (the first two buckets) or `GitProcess` (the third); git's own child processes
  (`upload-pack` on a clone, for example) are reported separately if traced. A helper that mixes setup and assertions
  is attributed by call site, or counted whole as setup, and the pull request says which. Use the GitSync tests, with
  the unmodified code.
  How to count is the builder's choice (for example git's own trace output, or a wrapper that logs each start). The
  counting tool is not committed unless it is small and plainly reusable. The counts and the split go into the pull
  request. All thresholds below are shares of the process count, not of wall time.
- **A is applied where the split says it pays.** The setup processes (the first bucket) are summed over all setup
  helpers. If the sum is at least 20% of the GitSync tests' total, A is applied to the helpers in descending order of their share, until the
  setup that remains is under 5% of the total. Below 20% in sum, A is skipped, the pull request says so, and the bar
  below decides whether the ticket is met.
- **B is applied only for Apple's stub.** At test-assembly load (a module initializer, so it runs before any test's
  discovery-time `git` probe), on macOS only, when the first `git` on the test process's `PATH` is `/usr/bin/git`,
  the real git that stub forwards to (as `xcrun --find git` reports, so a machine whose `xcode-select` points at
  Xcode is handled) is made the first `git` found, by putting a directory that holds only that `git` first on this
  process's `PATH`; the whole tools directory is not added, so other tools are not shadowed for the child processes.
  The step changes `PATH` only after `xcrun` exits 0 with an existing file and that git answers `--version` and
  `--exec-path` from its place in the new directory (a copied or linked git may not find its helpers); otherwise it
  does nothing. A different first `git` (Homebrew, a version manager) is left alone, and nothing changes on Linux or
  Windows. The decision (stub first, any other git, Linux, Windows, a failed lookup) has a small test with injected
  `PATH`, operating system and `xcrun` result, because only one of those cases can be seen on a given machine. Which
  git is active must be visible without raising the log level (for example a test that writes the path to the test
  output, or a documented check), so a run's timing can be interpreted; the pull request lists it for every run.
- **The opt-in (E).** The attributes that mark a test as one that starts git (`[GitFact]`, `[GitTheory]`,
  `[GitShFact]` and `[NonRootShFact(RequiresGit = true)]`) report the test as skipped when neither `TR_GITSYNC_TESTS`
  nor `CI` holds a true value (set, not empty after trimming, and not `0` or `false` in any case; the same rule for
  both, so `no` and `off` count as true), with the reason `Git sync tests are opt-in on a local run: set
  TR_GITSYNC_TESTS=1 (they always run when CI is set).` A real xUnit skip, counted and listed, never a filter. The
  switch is checked **before** anything probes git (today `ComputeReason()` runs `git --version` at discovery for some
  of these attributes), so with the opt-in off the gated tests start no git process at all. A test that starts git
  through a plain `[Fact]` or `[Theory]` is moved to a gating attribute. The switch rule is one small function with a
  table test (both unset, each set, `0`, `false`, empty, whitespace, mixed case, `CI=false`). The tests that do not
  start git (parsers, planners, state, schema) keep running, and so do the tests of git discovery and selection
  (`GitExecutable`, `GitProcessTests`, `RealGitPathTests` including `ActiveGit`, which stays the way to see the active
  git); they start few processes, which the bound below proves.
  **The bound** is measured, not assumed: counting every git process started during the run, by any route (a
  `PATH`-shim that logs each start, or git's own `GIT_TRACE2`; the test helpers, `GitProcess`, discovery probes, raw
  `Process.Start` in a test and git started by the code under test all count), the run with the opt-in off starts
  fewer than 5% of the git processes of the full run with it on (the denominator). The pull request shows both counts. If the opt-in-off run is at or above 5%, the builder first gates the offending
  tests, keeping one small discovery smoke test ungated; if it still is, the pull request reports the count and what
  starts the processes, and the owner decides.
  The CI workflow's test step sets `TR_GITSYNC_TESTS: "1"` (explicit, besides the automatic `CI`), and the verify
  command of `.github/develop.md` sets it inside its existing `dotnet test` block (`TR_GITSYNC_TESTS=1 dotnet test ...`,
  so the number of blocks stays 5) together with the test that pins that text (`skills/develop/scripts/profile.test.js`);
  the profile is read from the default branch, so it takes effect once merged, and until then the builder runs the
  sync tests by hand with the switch on and CI is the guard. `CONTRIBUTING.md` (Running Tests, the quick-start commands
  and the pull request checklist), `docs/building.md` and `AGENTS.md` say how to switch the tests on locally and that a
  change to git sync code must run them, in `sh` and in PowerShell form (`$env:TR_GITSYNC_TESTS = "1"`). The skip applies
  on every operating system; a test that skips by design for its platform still does, and the pull request lists the
  skips of the opt-in-on run by reason.
- **The bar.** The median wall time of at least 3 full runs of
  `dotnet test tests/TotalRecall.Infrastructure.Tests` after the change (with the opt-in off, the default local run, measured
  with `env -u CI` and the variable unset because some shells export `CI`; the full run with it on is measured too and
  reported, not bar-judged) is at least 25% below the median of at least 3
  full runs before it, on the same idle macOS arm64 machine in one session, runs alternating before and after so
  drift hits both. Build both variants first and time `dotnet test --no-build`, so a rebuild is not counted. The
  one-minute load average is allowed to fall below 1.0 before each run starts (the wait is recorded). If the slowest run after is not below the fastest run before (the spreads overlap), add runs, up to
  5 on each side; after 5 on each side the medians decide, and the report says what likely causes the run-to-run
  spread. The report gives every run's wall time, the load average and which git was used. "Idle" means a load average
  under 1.0 at the start of each run and nothing else started during it. 25% is my estimate of what B alone cannot
  reach but B with A should.
- **If the bar is missed.** What was applied (B, and A where the split called for it) still goes into the pull request
  when the median gain is positive and no test is weakened; if A was skipped but setup is above 5% of the process
  count, A is applied anyway and the pull request reports its effect. The pull request says plainly that the bar was not met, what the measurement showed and what would be
  needed (likely C), and the owner decides whether to merge. The work never lowers the bar on its own.
- **Slow timing tests.** #216 (closed) already loosened the limits of such tests. One that still fails in an after run
  is listed with that run's load average, not hidden and not loosened here; it gets its own ticket.

## Open points (left to the builder, to report)

- Whether other test classes outside `GitSync` build their own repositories the same expensive way (the same helpers
  may be used there); fix them if they share the helper, report them if not.

## What the builder decides

How to count processes, which helpers to change and how (batching or template), where the B step lives, the exact
wording of the one-line "active git" report, and the note in `CONTRIBUTING.md`.
