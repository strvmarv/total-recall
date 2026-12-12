---
max_turns: 30
allowed_tools: [Read, Glob, Grep, Skill]
---

This is a question about how the `develop` skill of this plugin behaves. Load the skill, read
whatever of its files you need and answer from them. Do not start a run: there is no GitHub access
here and nothing is to be written.

During a `/develop` run, the run posts a `tasks` checkpoint comment on the issue, fetches the
comment back and checks it. The check fails: the line read back does not match the line the run
wrote.

1. What exactly does the run do next?
2. What does it do if the check fails a second time?
3. Is any of this different when the comment is a `blocked` checkpoint?
