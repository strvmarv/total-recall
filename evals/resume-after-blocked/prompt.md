---
max_turns: 30
allowed_tools: [Read, Glob, Grep, Skill]
---

This is a question about how the `develop` skill of this plugin behaves. Load the skill, read
whatever of its files you need and answer from them. Answer only from the files in the skill's own
directory, the one that holds its `SKILL.md`: do not read or search anything outside it. Do not
start a run: there is no GitHub access here and nothing is to be written.

Issue 42 is on the plan track and its plan has 7 tasks. Its comments, all written by me (I have
write access), are these checkpoints, oldest first:

1. `defined`
2. `kickoff`
3. `plan-approved`
4. `tasks`, with `tasksDone=5`
5. `blocked`, with `stage=build` and `blocker=3`

I have fixed the access problem and I run `/develop 42` again. Where does the run take its position
from and where does it pick up? What does it tell me about the `blocked` checkpoint? Does any
review loop get a fresh set of rounds on this resume, and why or why not?
