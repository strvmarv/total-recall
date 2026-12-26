// hooks/panel/sync.ts — the sidebar's Sync view: the last `panel sync` read, how the panel's last
// `sync now` ended, and the join, start or leave it runs. The rules are in sync-logic.js.
//
// The `syncTab` atom is read and written in this file alone: the mod loader refuses an imported one.
// Nothing here reaches the model. The address typed is kept in a module variable and never logged.
import { atom, read, update } from 'claude-code'
import type { EngineInterface } from 'claude-code'

import { findEngine } from './engine'
import { viewOf } from './now'
import { isDocked, logError } from './pane'
import { refreshReview } from './review'
import type { SyncModel } from './sync-draw'

// @ts-ignore: plain JavaScript without declarations, tested by sync-logic.test.js
import { readPanelSync, syncViewModel } from './sync-logic.js'
import type { PanelSyncRead, PanelSyncTab } from '../../types'

const EMPTY: PanelSyncTab = { read: null, ending: null, setup: null }
const syncTab = atom({ plugin: 'total-recall', key: 'syncTab' } as const, EMPTY)

// The command's own limits on its git calls come to about 11 seconds.
const TIMEOUT_MS = 15000
// What the engine exits with for a command it does not know.
const UNKNOWN_COMMAND = 2
// Between Leave and its confirm, as between `Forget` and its own in now.ts.
const DOUBLE_CLICK_MS = 500
const RUNNING = { join: 'joining', start: 'starting', leave: 'leaving' } as const

export type SetupKind = keyof typeof RUNNING

// Counts the resets: a read or a run begun before one is dropped.
let resets = 0
// The read that is out, and whether one was asked for meanwhile.
let out: object | null = null
let isAgain = false
// The list of what waits is read after a ready read of a joined machine: when asked for, and when its
// counts differ from those it was last read for.
let isListDue = false
let listed: string | null = null
// What was typed into the address field, or null while it holds what it was drawn with.
let typed: string | null = null
// When Leave was pressed, while it waits for its second press.
let askedAt: number | null = null

/** A change of the address field. */
export function noteAddress(value: string) {
  typed = value
}

/** The address a press sends: what was typed, or what the field was `drawn` with. */
export function addressOf(drawn: string) {
  return typed ?? drawn
}

/** Takes a pending Leave back. */
export function dropLeaveConfirm() {
  askedAt = null
}

/** Asks for the list of what waits to be read after the next read here. */
export function oweReviewRead() {
  isListDue = true
}

/** Whether the last read found this machine joined to git sync. */
export async function isJoinedRead($: EngineInterface) {
  const { read: found } = await read($, syncTab)

  return found?.state === 'ready' && found.git?.state === 'joined'
}

/** Whether the last read found an engine without `panel sync`. */
export async function isSyncUnavailable($: EngineInterface) {
  return (await read($, syncTab)).read?.state === 'unavailable'
}

// By what is kept: a read that failed leaves an earlier one, and the list is still due.
async function readDueList($: EngineInterface) {
  const { read: found } = await read($, syncTab)
  if (found?.state !== 'ready' || found.git?.state !== 'joined') return
  const counts = JSON.stringify([found.git.waiting, found.git.blocked])
  if (!isListDue && counts === listed) return
  isListDue = false
  listed = counts
  // Not waited for: a slow list must not hold the next read here.
  void refreshReview($, true)
}

// Null where there is no engine yet, of which nothing is said.
async function askSync($: EngineInterface): Promise<PanelSyncRead | null> {
  try {
    const found = await findEngine($)
    if (found.state === 'missing') return null
    if (found.state !== 'ready') return { state: 'failed' }
    const ran = await $.process.run([found.path, 'panel', 'sync', '--json'], { timeoutMs: TIMEOUT_MS })
    if (ran.exitCode === UNKNOWN_COMMAND) return { state: 'unavailable' }

    return ran.exitCode === 0 ? (readPanelSync(ran.stdout) as PanelSyncRead) : { state: 'failed' }
  } catch (error) {
    logError($, error)

    return { state: 'failed' }
  }
}

/**
 * Reads the sync and archive state while Sync is on show: one read at a time, and one more after it
 * when asked meanwhile. It never rejects.
 */
export async function refreshSyncTab($: EngineInterface): Promise<void> {
  if (out !== null) {
    isAgain = true

    return
  }
  // Taken before the first await: two triggers start one read.
  const mine = {}
  out = mine

  try {
    do {
      isAgain = false
      if ((await viewOf($)) !== 'sync' || !(await isDocked($)) || out !== mine) continue
      const found = await askSync($)
      if (found === null || out !== mine) continue
      await update($, syncTab, (known) => {
        // A read that failed leaves what an earlier one gave.
        const isKept = found.state === 'failed' && known.read?.state === 'ready'

        return out !== mine || isKept ? known : { ...known, read: found }
      })
      $.ui.invalidate('ui.render')
      if (out === mine) await readDueList($)
    } while (isAgain && out === mine)
  } catch (error) {
    logError($, error)
  } finally {
    // After a reset another may be out.
    if (out === mine) out = null
  }
}

/** Takes the last ending and any refusal away as a `sync now` starts, and returns what `setSyncEnding` takes. It never rejects. */
export async function startSyncRun($: EngineInterface): Promise<number> {
  const run = resets
  await setSyncEnding($, run, null)
  await dropRefusal($, run)

  return run
}

// What a setup run that did not work said goes with the next run. What one that worked said stays: a
// sync follows it at once.
async function dropRefusal($: EngineInterface, run: number) {
  try {
    if ((await read($, syncTab)).setup?.isRefused) await setSetup($, run, null)
  } catch (error) {
    logError($, error)
  }
}

/** How the run ended, unless a reset came since it started. It never rejects. */
export async function setSyncEnding($: EngineInterface, run: number, ending: string | null): Promise<void> {
  try {
    const known = await read($, syncTab)
    if (run !== resets || known.ending === ending) return
    await update($, syncTab, (kept) => (run === resets ? { ...kept, ending } : kept))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/**
 * A press of `Leave`, or of its confirm (`isSecond`). Whether it is time to leave: the confirm, pressed
 * late enough after the first press. It never rejects.
 */
export async function pressLeave($: EngineInterface, isSecond: boolean): Promise<boolean> {
  try {
    const at = await $.clock.now()
    if (!isSecond) askedAt = at
    else if (askedAt === null) return false
    // Another click of the same run: the wait starts again, as `Forget`'s does.
    else if (at - askedAt < DOUBLE_CLICK_MS) {
      askedAt = at

      return false
    } else {
      askedAt = null

      return true
    }
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }

  return false
}

/** Shows a setup run as out, in the place of what the last one said, and returns what `endSetup` takes. */
export async function startSetup($: EngineInterface, kind: SetupKind): Promise<number> {
  const run = resets
  askedAt = null
  // How an earlier sync ended goes too: it is not this run's.
  await setSyncEnding($, run, null)
  await setSetup($, run, { running: RUNNING[kind], lines: [] })

  return run
}

/**
 * Shows how a setup run ended, unless a reset came since it started. Whether none came, and so whether
 * what follows the run is still wanted. It never rejects.
 */
export async function endSetup($: EngineInterface, run: number, ending: { ok: boolean; lines: string[] }) {
  if (run !== resets) return false
  // A field drawn again after a success starts from the repository known then.
  if (ending.ok) typed = null
  await setSetup($, run, { running: null, lines: ending.lines, isRefused: !ending.ok })

  return run === resets
}

async function setSetup($: EngineInterface, run: number, setup: PanelSyncTab['setup']) {
  try {
    await update($, syncTab, (kept) => (run === resets ? { ...kept, setup } : kept))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/** Forgets what was read and how the last runs ended, dropping answers still out. It never rejects. */
export async function resetSyncTab($: EngineInterface): Promise<void> {
  resets += 1
  out = null
  isAgain = false
  isListDue = false
  listed = null
  typed = null
  askedAt = null
  try {
    // An empty one is not written again: a write draws the pane again.
    const known = await read($, syncTab)
    if (known.read === null && known.ending === null && !known.setup) return
    await update($, syncTab, () => EMPTY)
  } catch (error) {
    logError($, error)
  }
}

/** What the Sync view draws; `isSyncing` and `isSettingUp` while such a run of the panel's is out. */
export async function syncDrawing(
  $: EngineInterface,
  { isSyncing, isSettingUp, isDesktop }: { isSyncing: boolean; isSettingUp: boolean; isDesktop: boolean },
): Promise<SyncModel> {
  const { read: found, ending, setup } = await read($, syncTab)

  return syncViewModel({
    read: found, ending, setup, isSyncing, isSettingUp, isDesktop,
    leaveConfirm: askedAt !== null, typed, now: await $.clock.now(),
  }) as SyncModel
}
