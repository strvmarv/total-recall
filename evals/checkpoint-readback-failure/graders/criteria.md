---
type: llm
weight: 1
---

Judge only the four points below. The answer passes when it states all four, whatever else it also
says: other steps of stopping (such as posting a `blocked` checkpoint), file references, caveats,
inferences and other details are not judged. It fails only when one of the four is missing or
contradicted.

1. After the first failed read-back, the run edits the same comment in place, once, from the same
   file it posted, and reads it back again. It does not post a new comment as the retry and does
   not retry more than once.
2. After a second failure the run stops with blocker 6. The number 6 is given.
3. A `blocked` checkpoint that fails the read-back is not retried, and the run says so in its
   report.
4. The commits of a Re-approval are exempt from the spec check, and a commit that changes the spec
   in any other way is not exempt.
