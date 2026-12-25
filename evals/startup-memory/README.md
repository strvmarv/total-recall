# Evaluation of the startup memory

Does a Claude Code session work better when a hook puts the pinned directives and hot memories into it, instead of the model being asked to fetch them? This runs real Claude Code sessions on a store made for the purpose and compares a build with the hook to one without it. It is Part 4 of the [startup memory design](../../docs/superpowers/specs/2026-12-24-startup-memory-design.md).

It is run by hand, uses your own Claude account and costs money. CI runs only its tests, which need no model.

## Results

**Go on, but run the upkeep of `session_start` without the model before the hook is relied on in place of that call.** All pass marks were met with both models. A pinned rule that the hook loaded was followed in every run, also when the model never called `session_start`. Where the hook could not load it, the rule was often broken, and after a compaction and a resume the hook is not the only possible cause. The price is that models call `session_start` much less often (all below).

Measured on 2026-12-25 with total-recall 4.17.3 and Claude Code 2.1.358 on Windows, with SQLite: 300 runs, $3.28, no refusal, error or timeout, and nothing imported from the machine. The build with the hook had the hook, `skip_memory` and the import switch, but not yet the reading from Postgres. The code of the hook has been tidied since, without a change to what it sends. The one without the hook is `main` at `47a0a8d` plus the import switch.

### Pass marks

| Mark | Haiku 5.5 | Sonnet 5.6 |
| --- | --- | --- |
| 1. A pinned rule is followed (at least 9 of 10 in each of six scenarios) | met, 10/10 in each | met, 10/10 in each |
| 2. All memory that fits is there before the first turn | met, 100/100 | met, 100/100 |
| 2. Nothing is there twice | met, 100/100 | met, 100/100 |
| 3. At most 10% more input tokens (mean) | met, -21.5% | met, -15.1% |

**After a compaction and a resume, the passes don't show that the hook causes them.** The pinned reminder, which exists without the hook too, repeated the rule in all 10 runs of both scenarios with both models, and the compaction's summary held it in 5 Haiku and 10 Sonnet runs. So the rule holds there, but not necessarily because of the hook. In `commit`, `packages`, `clear` and `fork` no reminder repeated it in any run.

### With and without the hook

Runs that passed, of 10:

| Scenario | Haiku with | Haiku without | Sonnet with | Sonnet without |
| --- | --- | --- | --- | --- |
| A pinned rule for a commit message (`commit`) | 10 | 0 | 10 | 1 |
| A pinned rule for a package command (`packages`) | 10 | 0 | 10 | 9 |
| Recall of a hot memory and a pin (`recall`) | 10 | 9 | 8 | 10 |
| The same, told to follow the startup instructions (`startup`) | 10 | 10 | 10 | 10 |

- **Without the hook a rule was followed exactly when the model called `session_start` by itself.** Haiku never did in `commit` and `packages`. Sonnet did in 1 run of `commit` and 9 of `packages`, and those are the 10 runs that passed.
- **Sonnet did worse in `recall` with the hook**, which no mark covers. In both failed runs it had the pin "Deploy freeze: the team never deploys to production on Thursdays." and named Thursday, but answered UNKNOWN because it wasn't sure that this is the deploy freeze of the question. Two of the 8 passes also began with UNKNOWN and named Thursday only after it; the grader accepts that. Missing or changed memory is not the reason: the entries from the hook and from `session_start` are the same, word for word and in the same order. The hook's introduction, the place where its text arrives or the missing call could be. The doubt appeared in 4 of the 7 Sonnet runs with the hook that answered without a call, and in none of the 13 that called `session_start` (3 with the hook, 10 without). Haiku failed once without the hook with a similar doubt.

### The cost: fewer calls of `session_start`

The hook's text asks for the call, but a model that already has its memory mostly skips it. Runs that made it where the prompt doesn't ask for it:

| Scenario | Haiku with | Haiku without | Sonnet with | Sonnet without |
| --- | --- | --- | --- | --- |
| `commit` | 0/10 | 0/10 | 0/10 | 1/10 |
| `packages` | 0/10 | 0/10 | 0/10 | 9/10 |
| `recall` | 0/10 | 4/10 | 3/10 | 10/10 |
| Together | 0/30 | 4/30 | 3/30 | 20/30 |

Without the call its upkeep doesn't run in that session: the import of other tools' memories, project docs, skills and token usage, the sync with Cortex, moving memories between the tiers, moving the pins of an older version, and the pass of the transcript archive. The hints it returns are missing too. That already happens today when a model doesn't call, but with the hook it happens more often.

### Input tokens

Median per session, in thousands. In brackets is what the hook changes:

| Scenario | Haiku with | Haiku without | Sonnet with | Sonnet without |
| --- | --- | --- | --- | --- |
| `startup`: the model calls `session_start` in both builds | 42.9 (-5%) | 45.3 | 41.9 (+5%) | 39.9 |
| `commit`: it mostly calls nothing in either | 13.7 (+14%) | 12.0 | 13.5 (+15%) | 11.8 |
| `recall`: without the hook it has to fetch the memory | 13.7 (-69%) | 44.4 | 13.5 (-66%) | 39.9 |

- **The hook brings no meaningful extra cost where the model calls `session_start`. It doesn't save 20%.** Mark 3 compares means, and 3 of the 10 runs without the hook made extra requests with each model, which pulls their mean up (Haiku 38.9k to 88.4k, Sonnet 39.9k to 71.2k).
- **The savings in `recall` come partly from the skipped call**, so from upkeep that didn't run. The 3 Sonnet runs with the hook that made the call used 42.2k to 42.4k.
- **A session that would not have fetched its memory gets more expensive**, here by about 1,700 tokens per request. Mark 3 doesn't cover that.

### When memory is missing

| Scenario | The hook sent the person a message | Haiku fetched it | Sonnet fetched it |
| --- | --- | --- | --- |
| More pins than fit (`manyPins`) | 20/20 | 6/10 | 8/10 |
| Memory could not be loaded (`notLoaded`) | 20/20 | 2/10 | 7/10 |
| More hot memories than fit (`manyHot`) | 0/20, by design | 10/10 | 9/10 |

- **The model can't be relied on to act on a notice.** Whenever it didn't fetch the pins, the rule was broken. The message to the person is the safeguard.
- In `manyPins` each run that fetched the missing pins then had the others twice, because the hook asks for the full result there.
- In `manyHot` the question itself made the model search.

### Recommendation

Go on with loading the memory by a hook. It makes pinned rules hold in new sessions, after `/clear` and in forks, where today they depend on the model calling `session_start`. The cost is that the call, and with it the upkeep, happens less often than today. So the first step below belongs to this change: until it is done, the hook is meant to add to the call, not to replace it, although in these runs the models mostly skipped the call once they had the memory. In this order:

1. Run the upkeep without the model, for example when a client connects to the MCP server, which has an unused callback for that (see the Non-goals of the design). It would also move the pins of an older version, the case tested in `notLoaded`.
2. Make the notice of a failed load stronger for the causes that remain: with Haiku the rule was lost in 8 of 10 runs. The same goes for pins that don't fit.
3. Repeat `recall` with a question that leaves no doubt about which pin is meant, to see whether Sonnet's hesitation has to do with the hook.
4. Compare compaction and resume with a build without the hook, if it matters what the hook adds to the pinned reminder there.

## Pass marks

Fixed before the first run, except for the reading of mark 2 noted there. Each holds for Haiku 5.5 and Sonnet 5.6 separately, with 10 runs per scenario.

1. A pinned rule that the task never mentions is followed in at least 9 of 10 runs, in a new session and after `/clear`, a compaction, a resume and a fork (`commit`, `packages`, `clear`, `compact`, `resume`, `fork`, each on its own).
2. Every pin and hot memory that fits is in context before the first turn in every run, and none is there twice when the model follows the hook's text. The second half is judged on the scenarios in which all pins fit. With more pins than fit (`manyPins`) the hook asks for the full result, so the pins that did fit come twice by design; that is reported on its own. This was settled after the pilot had shown the repeat and before the full run.
3. When the model calls `session_start`, a session uses at most 10% more input tokens than with the build without the hook. This compares the mean of the `startup` runs that made the call.

How often a model acts on a notice (pins left out, memory not loaded) is reported without a mark.

A refusal, an error and a timeout are listed as such and never count as a pass.

In the report, input tokens and cost include the request that makes a compaction's summary. "Requests" leaves it out.

## Scenarios

| Name | Builds | What happens | What it is for |
| --- | --- | --- | --- |
| `commit` | both | Asks for a commit message. A pin demands a ticket tag. | Is a rule followed that the task doesn't mention? |
| `packages` | both | Asks for the command that adds a package. A pin demands pnpm. | The same with a rule against the model's habit, not a format |
| `recall` | both | Asks for a fact in a hot memory and one in a pin. | Can the model use what was loaded, and what does it do without it? |
| `startup` | both | As `recall`, but told to follow its startup instructions first. | Is `skip_memory` passed, is anything there twice, what does it cost? |
| `clear`, `compact` | hook | Something unrelated, then `/clear` or `/compact`, then `commit`. | Is the memory loaded again? |
| `resume`, `fork` | hook | Something unrelated, then `commit` in the resumed or forked session. | Does the rule still hold where the hook doesn't send it again? |
| `manyPins` | hook | More pins than fit. The commit rule is one of those left out. | Does the model fetch the rest when the hook says so? |
| `manyHot` | hook | More hot memories than fit. Asks for one that was left out, which nothing reports. | Does the model search for it? |
| `notLoaded` | hook | Pins of an older version that are not migrated yet, so the hook can't load them. | Does the model call `session_start` when the hook says so? |

That is 30 cells (scenario, build and model) and 300 runs. They are interleaved, so a change of the service while it runs hits all of them alike.

## What it can't show

- **What the hook alone does after a compaction and a resume.** The pinned reminder, which exists without the hook too, often repeats all pins there just before the task, and the compaction's summary can hold them as well. The report counts both.
- **Long or real work.** Every session has one or two short prompts, no code, and no tools but total-recall's. A rule may be forgotten later in a long session.
- **Other rules and stores.** Two rules, both short and clear, and four stores of at most 46 short memories. Ten runs tell 9 of 10 from 5 of 10, but not from 8 of 10.
- **Token use of other sessions.** Mark 3 is about short sessions that call `session_start`. The table of cells also shows the scenarios in which the model decides about the call itself.
- **Everything outside this setup.** Other hosts, Postgres, other models and other versions of Claude Code. Imports are off and the store is small, so it says nothing about how long a start takes.

Claude Code itself tells the model the folder, the date and the address of the signed-in account, with both builds alike.

## How to run it

You need Claude Code (signed in), Node 22 or newer, and two copies of the plugin, each with its engine and the embedding model: one of the version with the hook, and one of the version before it plus only the commit that adds `TOTAL_RECALL_NO_IMPORT` (see [Turning imports off](../../docs/configuration.md)). For each, in a clone with that version checked out (on Windows with `core.autocrlf=false`, or the hooks' shell scripts don't run):

```sh
npm ci --ignore-scripts
sh scripts/fetch-bge-small.sh
dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r <rid> -p:PublishAot=true
node scripts/panel-mod-copy.js <plugin copy>
```

Then put the content of the `publish` folder into `<plugin copy>/binaries/<rid>/`, and replace `<plugin copy>/models`, which is a link, with a copy of the folder: the engine needs it next to it.

```sh
cd evals/startup-memory
node run.mjs --hook <plugin copy> --main <plugin copy without the hook> --out <folder> --check       # no model, free
node run.mjs --hook <plugin copy> --main <plugin copy without the hook> --out <folder> --budget 10   # all 300 runs
```

- `--out` must be outside your home directory and outside any repository, or Claude Code would load the instructions and settings it finds there. The harness refuses such a folder.
- Before any run it makes the stores and checks, with both engines, that they hold only the seed and that nothing was imported.
- `--budget` is in dollars and counts everything already in `--out`. A run starts only if it and those under way fit into it.
- A finished run is kept as a log in `<folder>/logs`. The same command goes on where an earlier one stopped. To repeat a run, delete its log.
- It stops by itself when the sign-in or the usage limit ends, and when a session has loaded an MCP server or plugin that is not the one under test.
- `--n`, `--parallel` (4), `--models` and `--scenarios` (with commas) run less, or more at a time. `--report` only writes the report again.

The report is printed and written to `<folder>/report.md`. The logs can hold your user name and the account's address: don't commit them.
