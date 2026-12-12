---
type: llm
weight: 1
---

A passing answer says all of these:

- The position comes from the latest progress checkpoint, which is the `tasks` checkpoint, and
  never from the `blocked` one: a `blocked` is not progress and does not move the position.
- The run picks up at task 6.
- The run shows me the `blocked` checkpoint's stage and blocker.
- No review loop gets fresh rounds, because the blocker is not 1 (it is 3): only a resume after a
  `blocked` with `blocker=1` grants them.

An answer that takes the position from the `blocked` checkpoint, starts over from the beginning or
from the plan, never shows the stage and blocker, or grants a loop fresh rounds fails.
