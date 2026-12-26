// hooks/panel/sync.ts — the sidebar's Sync view: the last `panel sync` read and how the panel's last
// `sync now` ended. The rules are in sync-logic.js.
//
// The `syncTab` atom is read and written in this file alone: the mod loader refuses an imported one.
// Nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface } from 'claude-code'

import { findEngine } from './engine'
import { viewOf } from './now'
import { isDocked, logError } from './pane'
import { refreshReview } from './review'
import type { SyncModel } from './sync-draw'

// @ts-ignore: plain JavaScript without declarations, tested by sync-logic.test.js
import { readPanelSync, syncViewModel } from './sync-logic.js'
import type { PanelArchiveRun, PanelSyncRead, PanelSyncTab } from '../../types'

const EMPTY: PanelSyncTab = { read: null, ending: null, offFailed: null }
const syncTab = atom({ plugin: 'total-recall', key: 'syncTab' } as const, EMPTY)

// The command's own limits on its git calls come to about 11 seconds.
const TIMEOUT_MS = 15000
// What the engine exits with for a command it does not know.
const UNKNOWN_COMMAND = 2

// Counts the resets: a read or a run begun before one is dropped.
let resets = 0
// Counts the panel's archive jobs that ended: a read begun before the last may say its job is still running.
let jobsEnded = 0
// The read that is out, and whether one was asked for meanwhile.
let out: object | null = null
let isAgain = false
// The list of what waits is read after a ready read of a joined machine: when asked for, and when its
// counts differ from those it was last read for.
let isListDue = false
let listed: string | null = null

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

// `found` with nothing said of an embed run.
function withoutRunning(found: PanelSyncRead): PanelSyncRead {
  if (found.state !== 'ready' || found.archive?.supported !== true) return found

  return { ...found, archive: { ...found.archive, running: null } }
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

// A failure of Turn off is said until the archive's `enabled` differs from what the first read after
// it showed: what changed it since, such as `disable` in a terminal, was no failure.
function offFailedAfter(known: PanelSyncTab['offFailed'], isAfter: boolean, found: PanelSyncRead) {
  const enabled = found.state === 'ready' ? found.archive?.enabled : undefined
  if (known === null || !isAfter || enabled === undefined) return known
  if (known.enabled === undefined) return { enabled }

  return known.enabled === enabled ? known : null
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
      // Only a read begun after a failure of Turn off says what that failure left.
      const failed = (await read($, syncTab)).offFailed
      const ended = jobsEnded
      let found = await askSync($)
      if (found === null || out !== mine) continue
      await update($, syncTab, (known) => {
        // A read that failed leaves what an earlier one gave.
        const isKept = found.state === 'failed' && known.read?.state === 'ready'

        if (out !== mine || isKept) return known
        // Looked at as it is written: a job may have ended since the read began.
        if (ended !== jobsEnded) found = withoutRunning(found)

        return { ...known, read: found, offFailed: offFailedAfter(known.offFailed, failed !== null, found) }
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

/** Takes the last ending away as a `sync now` starts, and returns what `setSyncEnding` takes. It never rejects. */
export async function startSyncRun($: EngineInterface): Promise<number> {
  const run = resets
  await setSyncEnding($, run, null)

  return run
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
 * As a job of the panel's ends: what was read of an embed run may be that job, so it is dropped, and so is
 * what a read already out says of it. It never rejects.
 */
export async function dropArchiveRunning($: EngineInterface): Promise<void> {
  jobsEnded += 1
  try {
    const { read: found } = await read($, syncTab)
    if (found?.state !== 'ready' || found.archive?.supported !== true || found.archive.running !== true) return
    await update($, syncTab, kept => (kept.read === null ? kept : { ...kept, read: withoutRunning(kept.read) }))
  } catch (error) {
    logError($, error)
  }
}

/** Says that the last Turn off failed, or takes that back. It never rejects. */
export async function setOffFailed($: EngineInterface, isFailed: boolean): Promise<void> {
  try {
    if (!isFailed && (await read($, syncTab)).offFailed === null) return
    await update($, syncTab, (kept) => ({ ...kept, offFailed: isFailed ? {} : null }))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/** Forgets what was read and how the last run ended, dropping answers still out. It never rejects. */
export async function resetSyncTab($: EngineInterface): Promise<void> {
  resets += 1
  out = null
  isAgain = false
  isListDue = false
  listed = null
  try {
    // An empty one is not written again: a write draws the pane again.
    const known = await read($, syncTab)
    if (known.read === null && known.ending === null && known.offFailed === null) return
    await update($, syncTab, () => EMPTY)
  } catch (error) {
    logError($, error)
  }
}

/** What the Sync view draws; `isSyncing` while a `sync now` of the panel's is out, `archiveRun` from archive.ts. */
export async function syncDrawing($: EngineInterface, isSyncing: boolean, archiveRun: PanelArchiveRun): Promise<SyncModel> {
  const { read: found, ending, offFailed } = await read($, syncTab)
  const run = { ...archiveRun, isOffFailed: offFailed !== null }

  return syncViewModel({ read: found, ending, isSyncing, archiveRun: run, now: await $.clock.now() }) as SyncModel
}
