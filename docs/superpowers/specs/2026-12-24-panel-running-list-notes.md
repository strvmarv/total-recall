# Running list (#289): what the probe saw

Claude Code 2.1.355, desktop app Code tab, 2026-12-24. A temporary mod recorded ids, types, statuses and
prompt origin kinds.

| Observation | Seen |
|---|---|
| `$.agent.list()` answers | Yes; a nested agent carries `parentId`; a parent waiting on its child reads `waiting` |
| Agent listed right after `agent.spawn`'s `next(e)` | Yes. The hook also ran when a finished agent was woken by a message |
| Woken agent reads busy at its `turn.start` | Yes, `running` |
| Top-level background agent after it ends | Stays listed as `completed`; at its `turn.complete` it already reads `completed` |
| Nested agent after it ends | Gone from the list at its own `turn.complete`; never read as `completed` |
| `classic.Stop` with `background_tasks` | Yes; types seen: `shell`, `subagent`. An agent's own `SubagentStop` still lists it as `running` |
| `classic.SubagentStop` | Also raised for an agent id that `$.agent.list()` never held |
| `prompt.submit` origins | A prompt typed in the desktop app is `composer`; a background notification is `task-notification`; a subagent's hand-back is `peer` |
| Top-level agent a few minutes later | Gone from the list |

Not observed: a teammate (none started), a foreground agent (none in this session), `/clear` while an agent
runs (it would have dropped the building session's context; a mod test covers it).
