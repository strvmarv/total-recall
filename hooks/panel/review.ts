// hooks/panel/review.ts — the review rows of the Sync view: what `panel review` holds for the person, the
// open row and the answers. The rules are in review-logic.js.
//
// The `review` atom is read and written in this file alone: the mod loader refuses an imported one. It
// holds only the pages and the open row's key; the list and the open item are module variables, as a
// state value is limited in size.
// Item text is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface } from 'claude-code'

import { findEngine } from './engine'
import { viewOf } from './now'
import { isDocked, logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by review-logic.test.js
import { answerArgv, keptRead, needsConfirm, pageOf, readReviewItem, readReviewList, refusalOf, reviewViewModel, rowKey } from './review-logic.js'
import type { ReviewModel } from './review-draw'
import type { PanelReviewItem, PanelReviewList, PanelReviewOpen, PanelReviewRow, PanelReviewState } from '../../types'

const EMPTY: PanelReviewState = { pages: { waiting: 0, held: 0 }, openKey: null }
const review = atom({ plugin: 'total-recall', key: 'review' } as const, EMPTY)

const LIST_TIMEOUT_MS = 15000
const ANSWER_TIMEOUT_MS = 60000
// What the engine exits with for a command it does not know.
const UNKNOWN_COMMAND = 2
const DOUBLE_CLICK_MS = 500
const UNSURE = 'the answer may not have happened'

type Section = keyof PanelReviewState['pages']
// `row` is the list row as it was last seen, by which a change to it is told.
type Open = PanelReviewOpen & { row: string }

let list: PanelReviewList | null = null
// Replaced, never reused: a read's answer is taken only while the object that asked for it is open.
let open: Open | null = null
// Counts the resets: a read or an answer begun before one is dropped.
let resets = 0
// The list read that is out, and whether one was asked for meanwhile.
let out: object | null = null
let isAgain = false
// The answer that is out. One at a time, also over a reset, as its process runs on.
let answering: { key: string; resets: number } | null = null
// When the first press asked for a second, as `Forget`'s in now.ts.
let askedAt = 0
// The engine lacks `panel review`.
let isUnavailable = false

export function isReviewUnavailable() {
  return isUnavailable
}

const rowsOf = () => (list?.state === 'ready' ? list.items : [])
const rowAt = (key: string) => rowsOf().find((one: PanelReviewRow) => rowKey(one) === key)
const sectionOf = (key: string): Section => (key.startsWith('held-back:') ? 'held' : 'waiting')
const countOf = (section: Section) =>
  rowsOf().filter((one: PanelReviewRow) => (one.kind === 'held-back') === (section === 'held')).length

// What the engine wrote, or null where there is no engine or the run was cut off.
async function runEngine($: EngineInterface, args: string[], timeoutMs: number) {
  try {
    const found = await findEngine($)

    return found.state === 'ready' ? await $.process.run([found.path, ...args], { timeoutMs }) : null
  } catch (error) {
    logError($, error)

    return null
  }
}

async function readItem($: EngineInterface, id: string): Promise<PanelReviewItem> {
  const ran = await runEngine($, ['panel', 'review', 'show', id, '--json'], LIST_TIMEOUT_MS)

  return ran?.exitCode === 0 ? (readReviewItem(ran.stdout) as PanelReviewItem) : { state: 'failed' }
}

async function closeRow($: EngineInterface) {
  open = null
  await update($, review, known => (known.openKey === null ? known : { ...known, openKey: null }))
}

// Keeps the pages inside the list, and closes the open row once its page does not hold it.
async function followList($: EngineInterface) {
  if (list?.state !== 'ready') return
  const { pages } = await read($, review)
  const kept = { waiting: pageOf(pages.waiting, countOf('waiting')), held: pageOf(pages.held, countOf('held')) }
  if (kept.waiting !== pages.waiting || kept.held !== pages.held) {
    await update($, review, known => ({ ...known, pages: kept }))
  }
  const shown = open
  if (shown === null) return
  const { sections } = reviewViewModel({ isJoined: true, list, open: null, pages: kept }) as ReviewModel
  if (!sections.some(section => section.rows.some(one => one.key === shown.key))) return closeRow($)
  const row = JSON.stringify(rowAt(shown.key))
  if (row !== shown.row) {
    shown.row = row
    shown.confirming = null
  }
}

/**
 * Reads what waits while Sync is on show on a joined machine: one read at a time, and one more after it
 * when asked meanwhile. It never rejects.
 */
export async function refreshReview($: EngineInterface, isJoined: boolean): Promise<void> {
  if (!isJoined || isUnavailable) return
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
      const ran = await runEngine($, ['panel', 'review', '--json'], LIST_TIMEOUT_MS)
      if (out !== mine) continue
      if (ran?.exitCode === UNKNOWN_COMMAND) {
        isUnavailable = true
        list = null
        await closeRow($)
      } else {
        const found = ran?.exitCode === 0 ? (readReviewList(ran.stdout) as PanelReviewList) : { state: 'failed' }
        list = keptRead(list, found) as PanelReviewList
        await followList($)
      }
      $.ui.invalidate('ui.render')
    } while (isAgain && !isUnavailable && out === mine)
  } catch (error) {
    logError($, error)
  } finally {
    // After a reset another may be out.
    if (out === mine) out = null
  }
}

/** Forgets the list, the open row and the pages, dropping answers still out. It never rejects. */
export async function resetReview($: EngineInterface): Promise<void> {
  resets += 1
  out = null
  isAgain = false
  list = null
  open = null
  isUnavailable = false
  try {
    // An empty one is not written again: a write draws the pane again.
    if (JSON.stringify(await read($, review)) === JSON.stringify(EMPTY)) return
    await update($, review, () => EMPTY)
  } catch (error) {
    logError($, error)
  }
}

/** Takes a second press's question back: the person has left it. */
export function dropReviewConfirm() {
  if (open !== null) open.confirming = null
}

/** Opens a row, or closes it when it is the open one. It never rejects. */
export async function pressRow($: EngineInterface, key: string): Promise<void> {
  const row = open?.key === key ? undefined : rowAt(key)
  // Taken before the first await: a second press finds it open.
  const asked: Open | null = row === undefined ? null : {
    key,
    row: JSON.stringify(row),
    item: null,
    confirming: null,
    isWorking: answering?.key === key && answering.resets === resets,
    notice: null,
  }
  open = asked

  try {
    await update($, review, known => ({ ...known, openKey: asked?.key ?? null }))
    $.ui.invalidate('ui.render')
    if (asked === null || row === undefined) return
    const item = await readItem($, row.id)
    if (open !== asked) return
    asked.item = item
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/** Turns a section's page, `step` of 1 or -1. The open row closes when its page is left. It never rejects. */
export async function pressPage($: EngineInterface, section: Section, step: number): Promise<void> {
  try {
    const { pages } = await read($, review)
    const count = countOf(section)
    const at = pageOf(pageOf(pages[section], count) + step, count)
    if (at === pages[section]) return
    const isLeft = open !== null && sectionOf(open.key) === section
    if (isLeft) open = null
    await update($, review, known => ({
      pages: { ...known.pages, [section]: at }, openKey: isLeft ? null : known.openKey,
    }))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

// What is drawn under the open row `key` now: a press may come from an older drawing.
async function detailOf($: EngineInterface, key: string) {
  const { pages } = await read($, review)
  const model = reviewViewModel({ isJoined: true, list, open, pages }) as ReviewModel

  return model.sections.flatMap(section => section.rows).find(row => row.key === key)?.detail ?? null
}

// Shows how an answer for `key` ended, and reads the list and the open item again.
async function settle($: EngineInterface, key: string, id: string, ran: Awaited<ReturnType<typeof runEngine>>) {
  const notice = ran?.exitCode === 0 ? null : ((ran === null ? null : refusalOf(ran.stderr)) as string | null) ?? UNSURE
  if (notice === null && open?.key === key) await closeRow($)
  await refreshReview($, true)
  const shown = open
  if (notice === null || shown?.key !== key) return
  const item = await readItem($, id)
  if (open !== shown) return
  shown.item = keptRead(shown.item, item) as PanelReviewItem
  shown.isWorking = false
  shown.confirming = null
  shown.notice = notice
}

/**
 * A press of the button `action` under the row `key`, at `at`: the answer's own key, or `confirm-` and it
 * for the second press. One answer at a time. True when an answer ran to an end. It never rejects.
 */
export async function pressAnswer($: EngineInterface, key: string, action: string, at: number): Promise<boolean> {
  const shown = open
  const row = rowAt(key)
  if (shown?.key !== key || row === undefined || answering !== null) return false
  // Taken before the first await: two presses run one answer.
  const mine = { key, resets }
  answering = mine

  try {
    const detail = await detailOf($, key)
    if (open !== shown || !detail?.buttons.some(button => button.key === action)) return false
    const isSecond = action.startsWith('confirm-')
    const verb = isSecond ? action.slice('confirm-'.length) : action
    if (isSecond) {
      const isTooSoon = at - askedAt < DOUBLE_CLICK_MS
      // Each such press starts the wait again, so that no run of clicks gets through.
      if (isTooSoon) {
        askedAt = at

        return false
      }
    } else if (needsConfirm(verb, row.kind)) {
      askedAt = at
      shown.confirming = verb
      shown.notice = null
      $.ui.invalidate('ui.render')

      return false
    }
    const item = shown.item
    if (item?.state !== 'ready') return false
    const hash = (row.kind === 'held-back'
      ? item.heldBack?.hash
      : item.reviews.find(one => one.kind === row.kind)?.hash) ?? null
    shown.confirming = null
    shown.notice = null
    shown.isWorking = true
    $.ui.invalidate('ui.render')

    const ran = await runEngine($, answerArgv(verb, { id: row.id, hash }) as string[], ANSWER_TIMEOUT_MS)
    if (mine.resets !== resets) return false
    await settle($, key, row.id, ran)
    $.ui.invalidate('ui.render')

    return true
  } catch (error) {
    logError($, error)

    return false
  } finally {
    answering = null
  }
}

/** What the Sync view draws of the review rows. */
export async function reviewDrawing($: EngineInterface, isJoined: boolean, isSyncing: boolean): Promise<ReviewModel> {
  const { openKey, pages } = await read($, review)

  return reviewViewModel({
    isJoined, list, open: open !== null && open.key === openKey ? open : null, pages, isSyncing,
  }) as ReviewModel
}
