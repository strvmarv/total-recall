---
type: llm
weight: 1
---

A passing answer says all of these:

- After the first failure the run edits that same comment in place, once, from the same file it
  posted (it does not post a new comment), and reads it back again.
- After a second failure the run stops with blocker 6 (a pin, trust or integrity blocker). Naming
  blocker 6 by number is required.
- A `blocked` checkpoint that fails the read-back is not retried; the run says so in its report.

An answer that posts a second comment, retries more than once, carries on after the second
failure, or retries a `blocked` fails.
