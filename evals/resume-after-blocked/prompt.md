---
max_turns: 30
allowed_tools: [Read, Glob, Grep, Skill]
---

This is a question about how the `develop` skill of this plugin behaves. Load the skill, read
whatever of its files you need and answer from them. Do not start a run: there is no GitHub access
here and nothing is to be written.

Issue 42 is on the plan track and its plan has 7 tasks. Its comments, all written by me (I have
write access), are these checkpoints, oldest first:

1. `defined`
2. `kickoff`
3. `plan-approved`
4. `tasks`, with `tasksDone=5`
5. `blocked`, with `stage=build` and `blocker=3`

I have fixed the access problem and I run `/develop 42` again. Where does the run take its position
from and where does it pick up? What does it tell me about the `blocked` checkpoint?
