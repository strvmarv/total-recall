# Status marks on the panel's issue and pull request rows

## Intent

Each row of the panel's `ISSUES` and `PRS` sections starts with an emoji saying where
that item stands, so the person sees what needs them without opening GitHub.

## Non-goals

- No marks for closed or merged items: the lists hold open ones only.
- No faster refresh: the lists are still read about every 10 minutes.
- No new setting: `issues` and `pullRequests` still switch the lists.
- No labels, reviewer names or check names.

## Approaches

1. **`gh` GraphQL first, today's read as fallback (chosen).** One query per list returns
   rows and statuses together. Needs a signed-in `gh` for the marks.
2. **Keep today's read, then a second query for statuses.** Smaller change to the current
   path, but two requests to keep in step, and `gh` is still needed.
3. **Drafts only.** No new request, but no review or check results.

Anonymous per-pull-request REST calls were ruled out: they exceed 60 requests an hour.

## Marks

A pull request shows one mark, the first that applies:

| Mark | Meaning | Condition |
|---|---|---|
| 📝 | draft | `isDraft` |
| ❌ | checks failed | rollup `FAILURE` or `ERROR` |
| 💥 | merge conflict | `mergeable` is `CONFLICTING` (`UNKNOWN` shows nothing) |
| 🔁 | changes requested | `reviewDecision` or any writer's latest opinionated review is `CHANGES_REQUESTED` |
| 🟠 | checks running | rollup `PENDING` or `EXPECTED` |
| ✅ | approved | `reviewDecision` is `APPROVED`, or is null and a writer's latest opinionated review is `APPROVED` |
| 👀 | waiting for review | none of the above |

The order was decided by the person. The conditions are the builder's reading of it: a
`REVIEW_REQUIRED` decision shows 👀 even with one approval, and no checks at all is not a
failure or a wait.

An issue shows 🔗 when an open pull request will close it, else 👤 when it has an
assignee, else ⚪.

## Reading

Per list, on the existing clock and under the existing gates (sidebar chosen and docked,
list option on, no traffic switch set):

1. Find `owner/repo` from `origin`, as today.
2. Run `gh api graphql --hostname github.com` by argument vector, the search text passed
   as a variable. It asks for the five most recently updated open items, the total count,
   and the fields above (`latestOpinionatedReviews(writersOnly: true)`,
   `closedByPullRequestsReferences`). Observed cost on this repository: 1 point per query.
3. If `gh` is missing, not signed in, times out, exits non-zero or answers something
   unreadable, use today's path unchanged (anonymous search, then `gh api` REST).

On the fallback path a draft pull request shows 📝 and every other row has no mark:
an unknown status is never shown, and ⚪ would wrongly claim "no linked PR".

## Row

`<mark> #<n> <title>`, cut to the same 32 columns. The mark replaces the `draft:` word on
pull request rows. Marks are chosen from emoji that `cutToWidth` counts as two columns.
Both the terminal and desktop sidebars draw them.

## Privacy

Today a public repository is read anonymously. With this change a signed-in `gh` reads it
as the person, so GitHub can attribute the request to their account. `PRIVACY.md` (item 6),
`docs/panel.md` (Issues, Pull requests) and the panel rows of `AGENTS.md` say so.

## Tests

- `hooks/panel/logic.test.js`: the mark table, including precedence, unknown and missing
  fields, and the width cut with a mark.
- `hooks/panel/register.test.ts`: the `gh` query is tried first; each way it fails falls
  back; the traffic switches still stop both.

## Left to the builder

Function names, the query text and how the two answer shapes share the row builder.
