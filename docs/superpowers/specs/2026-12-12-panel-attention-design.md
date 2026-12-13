# The panel shows what needs attention

Parent: #193, Part 5 (docs/superpowers/specs/2026-12-12-claude-code-panel-design.md)

## Why

total-recall can be running badly while looking fine: a backend that failed and fell back to the local store, memory embeddings that no longer match the configured model, retrieval that got worse, a failed startup self-test, or a newer release waiting. Today a person learns of these only from what the assistant happens to relay. The panel puts them in front of the person.

Success: each of these shows as its own row and raises a count on the one-line bar, and when none applies there is no trace of the section.

## Goals

- A NEEDS ATTENTION section at the top of the sidebar, with a count, and one row per condition.
- The bar shows the count in place of the pin part.
- A warning is shown only when it is known to apply. An unknown value raises nothing.

## Non-goals and anti-goals

- The sync rows (review items, held-back memories, failing sync) and the Review button: Part 6.
- Any button, and anything that updates, re-embeds or repairs. The rows only tell.
- Saying why something failed or what a self-test or regression found.
- A warning that shows because a value could not be read, or one that stays after its cause is gone and known to be gone.
- A panel that writes to the database, marks a release as seen, makes a network request or loads an embedding model to draw a row.

## What the person sees

```
│ NEEDS ATTENTION                  3 │
│ ! storage fell back to sqlite      │
│ ! embeddings out of date           │
│ ↑ 4.10.0 is available              │
│   update it in /plugin             │
```

Rows, in this order. The count is the number of conditions, not of lines.

| Row | Applies when | Known from |
|---|---|---|
| `! storage fell back to sqlite` | the server reported a failed backend | `session_start` result |
| `! embeddings out of date` | the stored memory embeddings were made by a different embedder than the configured one | `panel status` |
| `! retrieval quality dropped` | the server reported at least one regression alert | `session_start` result |
| `! startup self-test failed` | the server reported a failed self-test | `session_start` result |
| `↑ <version> is available`, with `update it in /plugin` | a newer release of the running channel is recorded | `panel status` |

The section sits above THIS SESSION. With no rows it is absent.

**Line bar.** With one or more conditions, `! <n> need attention` (`! 1 needs attention` for one) goes where the pin part goes, replacing it when there is one (there is none with `postgres` or without a readable status), and the rest of the line is unchanged: `● total-recall · ! 2 need attention · searches 14 · stored 3`. With none, the bar is as before.

## Warnings from the server

The mod reads three conditions from the result of a `session_start` call it sees pass by, made by the main conversation and successful, under either tool prefix:

- storage fallback: the result's `storage` text says a backend failed (`sqlite (cortex failed)` and the like);
- retrieval: `regressionAlerts` is a non-empty list;
- self-test: `smokeTest.passed` is `false`. A `null` `smokeTest` means the test was not due and raises nothing.

Behaviour:

- A newer `session_start` result replaces all three, so a condition that no longer applies goes away.
- They stay after `/clear` and `/resume`, as does the storage name on the status line: they describe the server process, which is still the same. (Part 2 emptied the storage name there; this changes that.)
- When the mod has seen no `session_start` result (the assistant has not called it, or the panel was loaded or reloaded after it did), the three are not shown.
- A result the mod cannot parse changes nothing.

Limits, which are the server's behaviour and not faults to fix here:

- The server builds the result once per process, so another `session_start` in the same process reports the same conditions. A condition can clear only after the server restarts.
- A failed self-test threshold is recorded as run, so after a restart `smokeTest` is normally `null` and that row is gone although nothing was repaired.
- After the server reconnects, the old rows stay until `session_start` is called again.

## Engine: two more values in `panel status`

`total-recall panel status --json` gains two keys, always present, with a line each in the plain summary. It stays read-only and offline.

- `reembed`: `true` or `false` when both the stored memory embedder fingerprint and the configured embedder's description can be read, else `null`. No embedding model is loaded and no file or directory is created. `null` with no database, no complete fingerprint, a configured embedder that cannot be described (for example a remote provider with no API key), and in `postgres` mode.
- `update`: the newer version as a string, else `null`. It is the version the update checker recorded for the running channel, shown when it is higher than the running version and, for a stable engine, is not a prerelease. `null` when `updates.notice` or `updates.check` is off, when `TOTAL_RECALL_NO_UPDATE_CHECK` switches the check off, for a dev build, and when the record is missing or unreadable. It is offered in every storage mode. Whether the person has already been told of the release does not matter: the row is a state, and reading it marks nothing.

Each value fails alone: one that cannot be read never drops another.

The row for embeddings says only what the database shows. A difference can mean a re-embed is running, waiting for a server, failed or turned off, so the row claims none of these. It goes away at the first refresh after the stored fingerprint matches.

## A large `session_start` result must arrive whole

Found while checking this design (Claude Code 2.1.346): a `session_start` result of 155,000 characters, which 150 long pins are enough to produce, is not handed on. Claude Code saves it to a file and puts an error message in its place. The warnings above would then be silently missing, and the assistant does not get its pinned directives inline either, which happens today without any panel.

The engine declares a larger result limit on the two tools that return the session context, `session_start` and `session_refresh`: `_meta["anthropic/maxResultSizeChars"]` of 500,000, the most Claude Code allows, in the tool list the engine serves and in the one the shim serves before the engine is ready. The same test with that setting delivered the whole result. Other hosts ignore the setting. A result above 500,000 characters is still diverted.

This reaches every Claude Code user with the next release, panel or not, so this part adds a `CHANGELOG.md` entry for it and notes it in `AGENTS.md`, alongside the usual panel notes.

The field is absent, not `null`, on every other tool: a client that validates the tool list could reject `"_meta": null`. Other hosts receive the field on these two tools. MCP's tool definition allows `_meta`; that another host accepts it is checked on one (pi or Codex) if it can be driven on the build machine, and listed as untried otherwise.

## Refresh and failures

The two engine values refresh with the rest of the panel status (session start, each prompt, each turn end, at most once a minute). Without a readable status, the server's warnings still show. Every failure rule of Parts 1 and 2 holds: hooks catch their own errors, block and rewrite nothing, and never wait on the engine.

Nothing is added to the model's context.

## Deviation from the parent design

- **No Update button.** The row says to update in `/plugin`. The design had a button that ran `/total-recall:commands update`, but for a marketplace install that command only tells the person to use `/plugin`. (The person's choice.)
- The server's warnings and the storage name survive `/clear` and `/resume`.
- **One change outside the panel:** the result limit on `session_start` and `session_refresh` (above). The parent design limits engine work to `panel status` and the usage import; this is added because the warnings depend on it. (The person's choice.)

## Approaches

1. **Engine values from `panel status`, server warnings from the `session_start` result (chosen, as the parent design).** Each value comes from where it really lives.
2. **Everything from the `session_start` result.** No engine change, but its update notice is given once and marks the release as told, it carries nothing about embeddings, and nothing shows until the assistant calls it.
3. **Everything from `panel status`.** Fallback, regression and self-test are known only inside the server process, so the server would have to start writing them to disk: a second writer and a stale-state problem, for no gain here.

## Testing

- C#: `reembed` over a matching, a differing, a missing and a partial fingerprint, no database, a provider that cannot be described and each storage mode; `update` over a newer, equal, older and prerelease record, a missing and a damaged record, each off switch and a dev build; the command leaves the data directory byte-identical and creates nothing.
- Node: parsing the two values and the three session fields; which rows and count each state gives; the bar's text with none, one and several, with and without a pin part.
- C# and shim: both tool lists carry the limit on the two tools, and no `_meta` key at all on any other. The list the shim serves before the engine is ready is covered by this test alone.
- `claude plugin validate` and `claude plugin test`: the section in the sidebar, the bar, replacement by a newer result, survival over `/clear` and `/resume`, a subagent's or failed `session_start` ignored, an unparsable result, and no row from a `null` value.
- A live check from the temporary copy with a locally published engine: a fallback produced by pointing the storage at an unreachable backend, an embeddings mismatch by changing the stored fingerprint in a scratch database, an update by a scratch record and an engine published with a lower version, the bar and the sidebar, and `/clear`. It also checks that a `session_start` result above 150,000 characters reaches the mod whole from the published engine. What cannot be driven (regression, self-test) is listed in the PR.

## Left to the builder

The module split, the exact wording of the plain-text summary lines, and how the mod keeps the server warnings across `/clear`.
