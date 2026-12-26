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
const NOT_APPLIED = 'total-recall: an answer in the Sync tab was not applied; open the row to see why'
const MAY_NOT_HAVE = 'total-recall: an answer in the Sync tab may not have happened; open the row to check'

type Section = keyof PanelReviewState['pages']
// `row` is the list row as it was last seen, by which a change to it is told; `readAt` numbers the read
// the item is from. What is drawn of an answer, out or failed, is not kept here: it outlives the open row.
type Open = Omit<PanelReviewOpen, 'isWorking' | 'isOtherOut' | 'notice'> & { row: string; readAt: number }

let list: PanelReviewList | null = null
// Replaced, never reused: a read's answer is taken only while the object that asked for it is open.
let open: Open | null = null
// Counts the resets: a read or an answer begun before one is dropped.
let resets = 0
// The list read that is out, and whether one was asked for meanwhile.
let out: object | null = null
let isAgain = false
// Numbers the reads of an item.
let itemReads = 0
// A press of an answer button is being handled: one at a time.
let isPressing = false
// The row whose answer's process is out, or whose change is being read. A reset does not end it.
let answeringKey: string | null = null
// What to say under a row whose answer failed, by its key: until a new press on it, an answer that is
// done, the row's leaving the list or a reset.
const notices = new Map<string, string>()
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

// The open row as it is drawn.
const openDrawn = () => (open === null ? null : {
  ...open,
  isWorking: answeringKey === open.key,
  isOtherOut: answeringKey !== null && answeringKey !== open.key,
  notice: notices.get(open.key) ?? null,
})

// Reads the open row's item. A read is taken only over one begun before it: an earlier one may end later,
// with what an answer has since changed.
async function loadItem($: EngineInterface, shown: Open, id: string) {
  itemReads += 1
  const ticket = itemReads
  const item = await readItem($, id)
  if (open !== shown || ticket < shown.readAt) return
  shown.readAt = ticket
  // A read that failed keeps what was shown.
  shown.item = keptRead(shown.item, item) as PanelReviewItem
}

async function closeRow($: EngineInterface) {
  open = null
  await update($, review, known => (known.openKey === null ? known : { ...known, openKey: null }))
}

// Keeps the pages inside the list, and closes the open row once its page does not hold it.
async function followList($: EngineInterface) {
  if (list?.state !== 'ready') return
  for (const key of notices.keys()) {
    if (rowAt(key) === undefined) notices.delete(key)
  }
  const { pages } = await read($, review)
  const kept = { waiting: pageOf(pages.waiting, countOf('waiting')), held: pageOf(pages.held, countOf('held')) }
  if (kept.waiting !== pages.waiting || kept.held !== pages.held) {
    await update($, review, known => ({ ...known, pages: kept }))
  }
  const shown = open
  if (shown === null) return
  const { sections } = reviewViewModel({ isJoined: true, list, open: null, pages: kept }) as ReviewModel
  if (!sections.some(section => section.rows.some(one => one.key === shown.key))) return closeRow($)
  const now = rowAt(shown.key)
  if (now === undefined || JSON.stringify(now) === shown.row) return
  // Another thing is held under this key now: what was read of the earlier one is not to be answered.
  shown.row = JSON.stringify(now)
  shown.confirming = null
  shown.item = null
  $.ui.invalidate('ui.render')
  await loadItem($, shown, now.id)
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
  notices.clear()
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
    readAt: 0,
    confirming: null,
  }
  open = asked

  try {
    await update($, review, known => ({ ...known, openKey: asked?.key ?? null }))
    $.ui.invalidate('ui.render')
    if (asked === null || row === undefined) return
    await loadItem($, asked, row.id)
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
  const model = reviewViewModel({ isJoined: true, list, open: openDrawn(), pages }) as ReviewModel

  return model.sections.flatMap(section => section.rows).find(row => row.key === key)?.detail ?? null
}

// Keeps how an answer for `key` ended, and reads the list and the open item again.
async function settle($: EngineInterface, key: string, id: string, ran: Awaited<ReturnType<typeof runEngine>>) {
  const notice = ran?.exitCode === 0 ? null : ((ran === null ? null : refusalOf(ran.stderr)) as string | null) ?? UNSURE
  if (notice === null) {
    notices.delete(key)
    if (open?.key === key) await closeRow($)
  } else {
    // Before the read below, which drops it where the row has left the list.
    notices.set(key, notice)
    if (open?.key !== key) $.ui.toast(notice === UNSURE ? MAY_NOT_HAVE : NOT_APPLIED)
  }
  await refreshReview($, true)
  const shown = open
  if (notice === null || shown?.key !== key) return
  await loadItem($, shown, id)
  shown.confirming = null
}

/**
 * A press of the button `action` under the row `key`, at `at`: the answer's own key, or `confirm-` and it
 * for the second press. One answer at a time. True when an answer ran to an end. It never rejects.
 */
export async function pressAnswer($: EngineInterface, key: string, action: string, at: number): Promise<boolean> {
  const shown = open
  const row = rowAt(key)
  if (shown?.key !== key || row === undefined || isPressing || answeringKey !== null) return false
  // Taken before the first await: two presses run one answer.
  isPressing = true
  const asked = resets

  try {
    const detail = await detailOf($, key)
    if (open !== shown || !detail?.buttons.some(button => button.key === action)) return false
    notices.delete(key)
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
      $.ui.invalidate('ui.render')

      return false
    }
    const item = shown.item
    if (item?.state !== 'ready') return false
    const hash = (row.kind === 'held-back'
      ? item.heldBack?.hash
      : item.reviews.find(one => one.kind === row.kind)?.hash) ?? null
    shown.confirming = null
    answeringKey = key
    $.ui.invalidate('ui.render')

    const ran = await runEngine($, answerArgv(verb, { id: row.id, hash }) as string[], ANSWER_TIMEOUT_MS)
    if (asked !== resets) return false
    await settle($, key, row.id, ran)

    return true
  } catch (error) {
    logError($, error)

    return false
  } finally {
    isPressing = false
    if (answeringKey !== null) {
      answeringKey = null
      // After the flag: what is drawn now has its buttons again.
      $.ui.invalidate('ui.render')
    }
  }
}

/** What the Sync view draws of the review rows. */
export async function reviewDrawing($: EngineInterface, isJoined: boolean, isSyncing: boolean): Promise<ReviewModel> {
  const { openKey, pages } = await read($, review)

  return reviewViewModel({
    isJoined, list, open: open?.key === openKey ? openDrawn() : null, pages, isSyncing,
  }) as ReviewModel
}
