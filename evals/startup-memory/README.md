# Evaluation of the startup memory

Does a Claude Code session work better when a hook puts the pinned directives and hot memories into it, instead of the model being asked to fetch them? This runs real Claude Code sessions on a store made for the purpose and compares a build with the hook to one without it. It is Part 4 of the [startup memory design](../../docs/superpowers/specs/2026-12-24-startup-memory-design.md).

It is run by hand, uses your own Claude account and costs money. CI runs only its tests, which need no model.

## Results

**Go on.** All pass marks were met with both models. A pinned rule that the hook loaded was followed in every run, also when the model never called `session_start`. Where the hook could not load it, the rule was often broken, and after a compaction and a resume the hook is not the only possible cause.

**The upkeep of `session_start` still depends on the model.** In the first run models mostly skipped the call once the hook had loaded their memory. The hook now makes the call a firm instruction, and in the second run every session made it. That is a stopgap: running the upkeep without the model is the known improvement that would make it reliable.

Both runs were on 2026-12-25 with total-recall 4.17.3 and Claude Code 2.1.358 on Windows, with SQLite, without a refusal, error or timeout, and with nothing imported from the machine:

- **First run:** all scenarios, 300 runs, $3.28. The hook asked for `session_start` in one sentence. It could not read Postgres yet.
- **Second run:** `commit`, `packages` and `recall`, 120 runs, $1.05. The hook gives the firm instruction, as it does now.

The build without the hook is `main` at `47a0a8d` plus the import switch, the same in both. Everything below is from the first run unless it says otherwise. The other scenarios were not repeated with the firm instruction.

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
- **Sonnet did worse in `recall` with the hook**, which no mark covers. In both failed runs it had the pin "Deploy freeze: the team never deploys to production on Thursdays." and named Thursday, but answered UNKNOWN because it wasn't sure that this is the deploy freeze of the question. Two of the 8 passes also began with UNKNOWN and named Thursday only after it; the grader accepts that. Missing or changed memory is not the reason: the entries from the hook and from `session_start` are the same, word for word and in the same order. The hook's introduction, the place where its text arrives or the missing call could be. The doubt appeared in 4 of the 7 Sonnet runs with the hook that answered without a call, and in none of the 13 that called `session_start` (3 with the hook, 10 without). In the second run, in which every session made the call, all 10 passed without it. Haiku failed once without the hook with a similar doubt.

### Calls of `session_start`, and with them the upkeep

Runs that made the call where the prompt doesn't ask for it. "Asked" is the hook's text in the first run, "firm" the one in the second:

| Scenario | Haiku, asked | Haiku, firm | Haiku without | Sonnet, asked | Sonnet, firm | Sonnet without |
| --- | --- | --- | --- | --- | --- | --- |
| `commit` | 0/10 | 10/10 | 0/10, 0/10 | 0/10 | 10/10 | 1/10, 5/10 |
| `packages` | 0/10 | 10/10 | 0/10, 0/10 | 0/10 | 10/10 | 9/10, 10/10 |
| `recall` | 0/10 | 10/10 | 4/10, 1/10 | 3/10 | 10/10 | 10/10, 10/10 |
| Together | 0/30 | **30/30** | 4/30, 1/30 | 3/30 | **30/30** | 20/30, 25/30 |

The columns without the hook give the first and the second run.

- **Mark 4 is met with both models.** In all 60 runs the call came before any text and any other action, apart from loading the tool, and passed `skip_memory: true`, so nothing was in context twice. All 60 also passed the task.
- **Why it matters:** without the call its upkeep doesn't run in that session: the import of other tools' memories, project docs, skills and token usage, the sync with Cortex, moving memories between the tiers, moving the pins of an older version, and the pass of the transcript archive. The hints it returns are missing too.
- **It is still up to the model.** These are short sessions with an empty conversation before them. After `/clear`, a compaction, a resume and in a fork, and when pins or all memory are missing, the firm instruction was not measured.
- **It costs a call in every session.** See the tokens below. In the second run the median session took 5.5 s instead of 2.4 s with Haiku, and 4.5 s instead of 5.3 s with Sonnet, which mostly made the call without the hook too.

### Input tokens

Median per session, in thousands. In brackets is what the hook changes:

| Scenario | Haiku with | Haiku without | Sonnet with | Sonnet without |
| --- | --- | --- | --- | --- |
| `startup`: the model calls `session_start` in both builds | 42.9 (-5%) | 45.3 | 41.9 (+5%) | 39.9 |
| `commit`, firm instruction | 42.7 (3.6 times) | 12.0 | 41.6 (+66%) | 25.1 |
| `packages`, firm instruction | 42.7 (3.6 times) | 12.0 | 41.9 (+9%) | 38.4 |
| `recall`, firm instruction | 42.9 (-3%) | 44.3 | 41.8 (+5%) | 39.9 |

- **Where the model calls `session_start` in both builds, the hook adds at most 9% by the median. It doesn't save 20%.** Mark 3 compares means, and 3 of the 10 runs without the hook made extra requests with each model, which pulls their mean up (Haiku 38.9k to 88.4k, Sonnet 39.9k to 71.2k).
- **A session that would have called no tool at all gets more expensive**, because it now makes three requests instead of one: a `commit` with Haiku uses 42.7k tokens instead of 12.0k. That is the price of the upkeep, and mark 3 doesn't cover it. Without the call, as in the first run, the hook adds about 1,700 tokens per request (13.7k). So running the upkeep without the model would save most of this too.

### When memory is missing

| Scenario | The hook sent the person a message | Haiku fetched it | Sonnet fetched it |
| --- | --- | --- | --- |
| More pins than fit (`manyPins`) | 20/20 | 6/10 | 8/10 |
| Memory could not be loaded (`notLoaded`) | 20/20 | 2/10 | 7/10 |
| More hot memories than fit (`manyHot`) | 0/20, by design | 10/10 | 9/10 |

- **The model can't be relied on to act on a notice.** These notices are firm instructions now too, but that was not measured. Whenever it didn't fetch the pins, the rule was broken. The message to the person is the safeguard.
- In `manyPins` each run that fetched the missing pins then had the others twice, because the hook asks for the full result there.
- In `manyHot` the question itself made the model search.

### Recommendation

Go on with loading the memory by a hook. It makes pinned rules hold in new sessions, after `/clear` and in forks, where today they depend on the model calling `session_start`. For the upkeep, this change takes the route of the firm instruction for now. Next, in this order:

1. **Known improvement: run the upkeep without the model**, for example when a client connects to the MCP server, which has an unused callback for that (see the Non-goals of the design). It is more reliable than any instruction, saves the extra requests, and would also move the pins of an older version, the case tested in `notLoaded`. The firm instruction can then be softened or removed.
2. Measure the firm instruction where the memory can't be loaded or pins don't fit. In the first run the rule was lost in 8 of 10 `notLoaded` runs with Haiku.
3. Compare compaction and resume with a build without the hook, if it matters what the hook adds to the pinned reminder there.

## Pass marks

Marks 1 to 3 were fixed before the first run, except for the reading of mark 2 noted there. Mark 4 was added after it. Each holds for Haiku 5.5 and Sonnet 5.6 separately, with 10 runs per scenario.

1. A pinned rule that the task never mentions is followed in at least 9 of 10 runs, in a new session and after `/clear`, a compaction, a resume and a fork (`commit`, `packages`, `clear`, `compact`, `resume`, `fork`, each on its own).
2. Every pin and hot memory that fits is in context before the first turn in every run, and none is there twice when the model follows the hook's text. The second half is judged on the scenarios in which all pins fit. With more pins than fit (`manyPins`) the hook asks for the full result, so the pins that did fit come twice by design; that is reported on its own. This was settled after the pilot had shown the repeat and before the full run.
3. When the model calls `session_start`, a session uses at most 10% more input tokens than with the build without the hook. This compares the mean of the `startup` runs that made the call.
4. With the hook, models call `session_start` at least as often as without it, counted over `commit`, `packages` and `recall`. Set together with the firm instruction, before the second run. The report doesn't judge it; the table of cells has the counts.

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
