# RUNNING section: busy first, newest first

## Intent
The newest live work stays at the top of the panel's RUNNING section.

## Design
- Two groups: busy (`pending`, `running`, `waiting`), then everything else. Each is newest first.
  Agents and background tasks are mixed.
- The agent tree stays. Top-level rows and each parent's children are sorted the same way. An agent with a
  busy descendant sorts as busy.
- An agent's age is `startTime` from `$.agent.list()`. Without it, the one seen later is the newer.
- A background task has no start time: the panel stamps it, by `id`, when it first sees it. That is at a
  turn's end, so it can sort as newer than an agent started during that turn.
- The cap of 8 keeps busy rows (and the parents above them) first, then fills from the top with the rest.

## Approaches
- Keep the tree, sort siblings (chosen): who started what stays visible.
- Flat list by status and time: strict order, but the nesting is lost.

## Non-goals
The TASKS section, the terminal sidebar, and what drops when.
