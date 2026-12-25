# Evaluation of the startup memory

Does a Claude Code session work better when a hook puts the pinned directives and hot memories into it, instead of the model being asked to fetch them? This runs real Claude Code sessions on a store made for the purpose and compares a build with the hook to one without it. It is Part 4 of the [startup memory design](../../docs/superpowers/specs/2026-12-24-startup-memory-design.md).

It is run by hand, uses your own Claude account and costs money. CI runs only its tests, which need no model.

## Results

Not measured yet.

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
