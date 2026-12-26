// hooks/panel/agents.ts — the desktop sidebar's RUNNING section: the panel's record of the session's
// agents and background tasks, and its reads of the agent list. Its rules are in agents-logic.js.
//
// The `running` atom is read and written in this file alone: the mod loader refuses an imported one.
// The record is held here; the atom only redraws, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Timer, TurnCompleteReason } from 'claude-code'

import { logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by agents-logic.test.js
import { backgroundOf, hideEnded, isBusy, isIdle, recordAgents, recordTurnEnd, runningOf } from './agents-logic.js'
import type { PanelRunning } from '../../types'

/** Whether the agents are shown now, so that they are to be read. */
export type IsShown = () => Promise<boolean>

const running = atom({ plugin: 'total-recall', key: 'running' } as const, null as PanelRunning | null)

const EMPTY: PanelRunning = { agents: [], background: [] }
const READ_MS = 5000
// A list that has not answered by now is given up: the reads behind it must not wait for ever.
const LIST_MS = 10000

// All are lost on a reload, which drops the record too.
let held: PanelRunning = EMPTY
// Counts the resets: a list asked for before one is dropped.
let resets = 0
// Counts the stretches the agents were not read in, a reset among them, and how many of them a list
// has since hidden the ended agents for.
let stretches = 1
let hidden = 0
let timer: Timer | null = null
// A stretch has begun that no read has followed, so a drawing of the sidebar asks for one.
let isUnread = false
// Rows have been written to the state, so a drawing may still show them.
let hasWritten = false

// One job for each read asked for, run one after another, so that an older list is never applied
// after a newer one, and a turn end or a hide keeps its place among them.
type Job = { isShown: IsShown; end?: { agentId: string; reason: TurnCompleteReason }; isHide?: true }
let jobs: Job[] = []
// The run of the jobs that is under way. A reset gives it up, as a list may never come.
let draining: Promise<void> | null = null

/** Stops the short timer; the next read hides the agents already ended. */
export function markStretch() {
  stretches += 1
  isUnread = true
  stopTimer()
}

function stopTimer() {
  timer?.cancel()
  timer = null
}

// An unchanged record is not written again: a write draws the desktop's pane again. Once rows were
// written, an emptied state is written even with an empty record, so that they go from the drawing.
async function publish($: EngineInterface) {
  const kept = await read($, running)
  const isEmpty = held.agents.length === 0 && held.background.length === 0
  const isSame = kept === null ? isEmpty && !hasWritten : JSON.stringify(kept) === JSON.stringify(held)
  if (isSame) return
  await update($, running, () => held)
  hasWritten ||= !isEmpty
}

// The agent list, or null once it has taken too long; a later answer is then dropped.
function listAgents($: EngineInterface) {
  return new Promise<Awaited<ReturnType<EngineInterface['agent']['list']>> | null>((resolve, reject) => {
    const limit = $.clock.after(LIST_MS, () => resolve(null))
    $.agent.list().then(
      listed => {
        limit.cancel()
        resolve(listed)
      },
      error => {
        limit.cancel()
        reject(error)
      },
    )
  })
}

// A read that fails or times out leaves the record as it was.
async function readList($: EngineInterface, asked: number) {
  try {
    const stretch = stretches
    const listed = await listAgents($)
    if (listed === null || asked !== resets) return
    const agents = recordAgents(held.agents, listed)
    held = { ...held, agents: hidden === stretch ? agents : hideEnded(agents) }
    hidden = stretch
  } catch (error) {
    logError($, error)
  }
}

async function runJob($: EngineInterface, { isShown, end, isHide }: Job, asked: number) {
  try {
    const isRead = await isShown()
    if (asked !== resets) return
    if (isRead) {
      isUnread = false
      await readList($, asked)
    } else {
      markStretch()
    }
    if (asked !== resets) return

    // After the list, which may still show the agent running or no longer hold it.
    if (end) held = { ...held, agents: recordTurnEnd(held.agents, end.agentId, end.reason) }
    if (isHide) held = { ...held, agents: hideEnded(held.agents) }
    await publish($)

    if (isRead && isBusy(held.agents)) timer ??= $.clock.every(READ_MS, () => void readAgents($, isShown))
    else stopTimer()
  } catch (error) {
    logError($, error)
  }
}

async function drain($: EngineInterface) {
  const asked = resets
  while (asked === resets && jobs.length > 0) await runJob($, jobs.shift()!, asked)
  if (asked === resets) draining = null
}

function queue($: EngineInterface, job: Job) {
  const last = jobs.at(-1)
  // A read or a hide still waiting reads for this one too. One behind a turn end does not: it would
  // put the end after a list asked for later.
  if (draining !== null && last !== undefined && !last.end && !job.end && !job.isHide) return draining
  jobs.push(job)
  draining ??= drain($)

  return draining
}

/** Reads the agents, where `isShown` says so. It never rejects. */
export function readAgents($: EngineInterface, isShown: IsShown) {
  return queue($, { isShown })
}

/** For a drawing of the shown sidebar: reads if none has followed the last stretch. It never rejects. */
export async function readIfUnread($: EngineInterface, isShown: IsShown) {
  if (!isUnread) return
  // Taken before the read: two drawings ask for one.
  isUnread = false
  await readAgents($, isShown)
}

/** A person's prompt: reads, then hides every agent ended by now. It never rejects. */
export function hideAtPrompt($: EngineInterface, isShown: IsShown) {
  return queue($, { isShown, isHide: true })
}

/** An agent's turn ended: reads, then records how it finished. It never rejects. */
export function noteTurnEnd($: EngineInterface, agentId: string, reason: TurnCompleteReason, isShown: IsShown) {
  return queue($, { isShown, end: { agentId, reason } })
}

/** The minute tick's read: an idle agent wakes or ends with no event the panel is sure to hear. */
export async function tickAgents($: EngineInterface, isShown: IsShown) {
  if (isIdle(held.agents)) await readAgents($, isShown)
}

/** Keeps a hook's `background_tasks`; a hook without them leaves the list. It never rejects. */
export async function keepBackground($: EngineInterface, tasks: unknown) {
  try {
    const now = await $.clock.now()
    const background = backgroundOf(tasks, held.background, now) as PanelRunning['background'] | null
    if (background === null) return
    held = { ...held, background }
    await publish($)
  } catch (error) {
    logError($, error)
  }
}

/** Empties the record and drops the lists still out. It never rejects. */
export async function resetRunning($: EngineInterface) {
  held = EMPTY
  resets += 1
  jobs = []
  draining = null
  markStretch()
  // The caller reads when the session is ready; the drawing this write brings must not before it.
  isUnread = false
  try {
    await publish($)
  } catch (error) {
    logError($, error)
  }
}

/** The section's rows and heading note, or null with nothing to list. */
export async function runningModel($: EngineInterface) {
  // Read for the redraw a change brings; /clear and /resume empty it, and `held` stands in.
  const kept = (await read($, running)) ?? held

  return runningOf(kept.agents, kept.background) as { rows: string[]; note: string | null } | null
}
