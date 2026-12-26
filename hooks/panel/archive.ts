// hooks/panel/archive.ts — the Sync view's upkeep of the transcript archive: its one job (a backfill or an
// embed run) and Turn off. The rules are in archive-logic.js and sync-logic.js.
//
// The two atoms are read and written in this file alone: the mod loader refuses an imported one.
// The engine's own output is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Timer } from 'claude-code'

import { findEngine } from './engine'
import { logError } from './pane'
import { dropArchiveRunning, refreshSyncTab, setOffFailed } from './sync'

// @ts-ignore: plain JavaScript without declarations, tested by archive-logic.test.js
import { cutOffText, endingText, readProgressLine, splitLines } from './archive-logic.js'
import type { PanelArchiveDrawn, PanelArchiveJob, PanelArchiveKind, PanelArchiveMarker, PanelArchiveRun } from '../../types'

const EMPTY: PanelArchiveDrawn = { ending: null, isConfirmingOff: false }
const drawn = atom({ plugin: 'total-recall', key: 'archiveRun' } as const, EMPTY)
// Says that a job is out. A reload keeps it and ends the job, which is how a cut-off one is known, so the
// panel's resets leave it alone.
const marker = atom({ plugin: 'total-recall', key: 'archiveMarker' } as const, null as PanelArchiveMarker | null)

const OFF_TIMEOUT_MS = 15000
const DOUBLE_CLICK_MS = 500
const REDRAW_MS = 1000

// The job that is out. /clear and /resume keep it; a reload ends its process with the module.
let job: PanelArchiveJob | null = null
// When its progress was last drawn, and the redraw that waits for the next second.
let drawnAt = -Infinity
let redraw: Timer | null = null
// A press of Turn off is being handled: one at a time.
let isPressing = false
// When the last press asked for another.
let askedAt = 0

// An unchanged value is not written: a write draws the pane again.
async function setDrawn($: EngineInterface, change: Partial<PanelArchiveDrawn>) {
  try {
    const known = await read($, drawn)
    const names = Object.keys(change) as (keyof PanelArchiveDrawn)[]
    if (names.every(name => known[name] === change[name])) return
    await update($, drawn, kept => ({ ...kept, ...change }))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/** Writes the marker of a job that is out where it is missing: /clear and /resume empty the state. It never rejects. */
export async function keepArchiveMarker($: EngineInterface): Promise<void> {
  try {
    const live = job
    if (live === null || (await read($, marker))?.kind === live.kind) return
    // Looked at again as it is written: the job may have ended, and its marker gone, meanwhile.
    await update($, marker, kept => (job === null ? kept : { kind: job.kind }))
  } catch (error) {
    logError($, error)
  }
}

async function dropMarker($: EngineInterface) {
  try {
    if ((await read($, marker)) === null) return
    // A job started meanwhile has its own.
    await update($, marker, kept => (job === null ? null : kept))
  } catch (error) {
    logError($, error)
  }
}

async function drawProgress($: EngineInterface) {
  const at = await $.clock.now()
  const wait = drawnAt + REDRAW_MS - at
  if (wait <= 0) {
    drawnAt = at
    $.ui.invalidate('ui.render')
  } else {
    // The last figure of a burst must not stay undrawn.
    redraw ??= $.clock.after(wait, () => {
      redraw = null
      drawnAt = at + wait
      $.ui.invalidate('ui.render')
    })
  }
}

// Runs the job's command to its end. `isCut` when a reload may have ended it.
async function runJob($: EngineInterface, mine: PanelArchiveJob) {
  let end: unknown = null
  let code: number | null = null
  let isStarted = false
  let child: ReturnType<EngineInterface['process']['spawn']> | null = null

  const take = (lines: string[]) => {
    for (const line of lines) {
      const found = readProgressLine(line)
      if (found?.type === 'end') end = found
      else if (found !== null) mine.progress = found
    }
  }

  try {
    const engine = await findEngine($)
    if (engine.state !== 'ready') return { end, code, isCut: false }
    await keepArchiveMarker($)

    child = $.process.spawn({ argv: [engine.path, 'transcripts', mine.kind, '--progress', 'json'] })
    let waiting = ''
    for (;;) {
      const piece = await child.next()
      isStarted = true
      if (piece.done) {
        // A last line without a line end.
        take([waiting])
        code = piece.value.code

        return { end, code, isCut: end === null && (code === null || piece.value.signal !== null) }
      }
      if (piece.value.stream !== 'stdout') continue
      const { lines, rest } = splitLines(waiting, piece.value.text)
      waiting = rest
      const last = mine.progress
      take(lines)
      if (mine.progress === last) continue
      await keepArchiveMarker($)
      await drawProgress($)
    }
  } catch (error) {
    logError($, error)
    // No child keeps running once the job is given up.
    try {
      await child?.return(undefined as never)
    } catch (closing) {
      logError($, closing)
    }

    return { end, code, isCut: isStarted && end === null }
  }
}

/** One `transcripts backfill` or `transcripts embed`, to its end; nothing while one is out. It never rejects. */
export async function runArchiveJob($: EngineInterface, kind: PanelArchiveKind): Promise<void> {
  // Taken before the first await: two presses start one job.
  if (job !== null) return
  const mine: PanelArchiveJob = { kind, progress: null }
  job = mine

  let isCut = false
  let ending = ''
  try {
    await setDrawn($, { ending: null })
    $.ui.invalidate('ui.render')
    const ran = await runJob($, mine)
    isCut = ran.isCut
    ending = endingText(kind, ran.end, ran.code)
    // While the job is still out: one started after this takes the ending away, never the reverse.
    await setDrawn($, { ending })
    await dropArchiveRunning($)
  } finally {
    job = null
  }

  if (!isCut) await dropMarker($)
  try {
    $.ui.toast(`total-recall: ${ending}`)
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
  void refreshSyncTab($)
}

// Whether `transcripts disable` ran and ended well.
async function runDisable($: EngineInterface) {
  try {
    const engine = await findEngine($)
    if (engine.state !== 'ready') return false
    const ran = await $.process.run([engine.path, 'transcripts', 'disable'], { timeoutMs: OFF_TIMEOUT_MS })

    return ran.exitCode === 0
  } catch (error) {
    logError($, error)

    return false
  }
}

/** A press of Turn off at `at`: the first asks for another, which turns the archive off. It never rejects. */
export async function pressTurnOff($: EngineInterface, at: number): Promise<void> {
  // Taken before the first await: two presses run one command.
  if (isPressing) return
  isPressing = true

  try {
    const { isConfirmingOff } = await read($, drawn)
    if (!isConfirmingOff || at - askedAt < DOUBLE_CLICK_MS) {
      // A press too soon starts the wait again, so that no run of clicks gets through.
      askedAt = at
      await setDrawn($, { isConfirmingOff: true })

      return
    }

    await setDrawn($, { isConfirmingOff: false })
    await setOffFailed($, false)
    if (!(await runDisable($))) await setOffFailed($, true)
    // Also after a failure, which may have changed the setting: the section says what is so.
    void refreshSyncTab($)
  } catch (error) {
    logError($, error)
  } finally {
    isPressing = false
  }
}

/** Takes a first press of Turn off back. It never rejects. */
export async function dropArchiveConfirm($: EngineInterface): Promise<void> {
  await setDrawn($, { isConfirmingOff: false })
}

/** Forgets how the last job ended, and a first press. A job that is out stays. It never rejects. */
export async function resetArchive($: EngineInterface): Promise<void> {
  await setDrawn($, EMPTY)
}

/** At a session's start: a marker with no job is of one that a reload cut off, which is said once. It never rejects. */
export async function recoverArchive($: EngineInterface): Promise<void> {
  try {
    if (job !== null) return
    const left = await read($, marker)
    if (left === null) return
    await setDrawn($, { ending: cutOffText(left.kind) })
    await dropMarker($)
  } catch (error) {
    logError($, error)
  }
}

/** What the Sync view draws of the upkeep; whether Turn off failed is sync.ts's to say. */
export async function archiveRunState($: EngineInterface): Promise<PanelArchiveRun> {
  return { ...(await read($, drawn)), job }
}
