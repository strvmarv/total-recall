# total-recall panel mockup (approved 2026-12-12)

Claude Code only. Sidebar by default; a one-line bar as the option and the automatic fallback. Numbers are examples.

## A. Sidebar, something needs attention

```
┌ total-recall ──────────────────────┐
│ [ Bar ]  [ Hide ]                  │
│                                    │
│ ● ready · sqlite    checked 1m ago │
│                                    │
│ NEEDS ATTENTION                  2 │
│ ! 3 sync items to review           │
│ [ Review ]                         │
│ ↑ 4.10.0 is available              │
│ [ Update ]                         │
│                                    │
│ THIS SESSION                       │
│ searches 14                 used 9 │
│ stored 3                           │
│                                    │
│ MEMORY                             │
│ 0 hot · 103 warm · 0 cold          │
│ [ Compact ]                        │
│                                    │
│ PINS                             3 │
│ ~69 tokens each injection          │
│                                    │
│ KNOWLEDGE                          │
│ 5 collections · 10,876 chunks      │
│                                    │
│ TOKENS USED         in         out │
│ today             1.2M         38k │
│ 7 days            6.4M        210k │
│ 30 days          24.1M        902k │
│                                    │
│ SYNC                 ● synced 4m   │
│ [ Sync now ]                       │
│                                    │
│ TASKS                       2 of 5 │
│ ● brainstorm                       │
│ ○ spec review                      │
│ ○ sign-off                         │
│ [ Clear ]                          │
└────────────────────────────────────┘
```

## B. When a section has nothing to say

- NEEDS ATTENTION is absent when nothing is wrong.
- SYNC is absent unless git sync is set up.
- TASKS is absent when the session has no tasks.
- A value that cannot be read is left out, never shown as 0.

## C. What can appear under NEEDS ATTENTION

```
! storage fell back to sqlite
! embeddings out of date
! retrieval quality dropped
! startup self-test failed
! 3 sync items to review
! 1 memory held back from sync
! sync failing for 2 days
↑ 4.10.0 is available
```

## D. First time only

```
┌ total-recall ──────────────────────┐
│ ● total-recall is on               │
│                                    │
│ It remembers corrections you make  │
│ and recalls them later, on this    │
│ machine.                           │
│                                    │
│ This panel shows it working.       │
│                                    │
│ [ Got it ]  [ Bar ]                │
└────────────────────────────────────┘
```

## E. Line bar

```
● total-recall · 3 pins ~69 tok · searches 14 · stored 3 · tasks 2/5        Sidebar  Hide
● total-recall · ! 2 need attention · searches 14 · stored 3                Sidebar  Hide
```

## F. Engine not ready

```
● total-recall · engine not installed yet                                            Hide
● total-recall · status unavailable · searches 2                            Sidebar  Hide
```

## G. Command

```
/total-recall-panel sidebar | line | off | status
```
