// hooks/panel/now.ts — the desktop sidebar's Now view: what the session recalled and stored, the open
// row, and the panel's own calls of the total-recall server. Its rules are in now-logic.js.
//
// The `now` atom is read and written in this file alone: the mod loader refuses an imported one.
// Memory text is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, McpToolResult } from 'claude-code'

import { isDocked, logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by now-logic.test.js
import { EMPTY_NOW, PAGE, PINS_MAX, changesEntry, isDone, isFallbackStore, nowModel, pinNotice, pinsOf, readDeleted, readEntry, readPinsPage, recordCall, serverNameOf, withText, withoutId } from './now-logic.js'
import type { NowModel, RowButton } from './now-draw'
import type { ListKey, OpenRow, PanelNow, PanelPins, PanelRow, PanelSync } from '../../types'

/** What the panel knows of the store: the storage name the status line shows, and the engine's status. */
export type Store = { storage: string | null; hasStatus: boolean; sync: PanelSync | null }

const now = atom({ plugin: 'total-recall', key: 'now' } as const, EMPTY_NOW as PanelNow)

// Not in `$.state`: a value there is limited in size, and a reload must drop these. A call's answer is
// taken only while the object that asked for it is still the open row, so replacing it drops the answer.
let open: OpenRow | null = null
// The list whose opened entry turned out to be gone.
let gone: ListKey | null = null
// The server the session's total-recall tools come from; null until a tool was seen or a call answered.
let serverName: string | null = null
// The pinned list may have changed since it was last read.
let isPinsOwed = false
// The read of the pinned list that is out, and whether another was asked for since it last looked. A
// reset gives it up, as an answer may never come, and the next read does not wait for it.
type PinsRead = { isAsked: boolean; ended: Promise<void> }
let pinsRead: PinsRead | null = null
// Counts the resets: a read begun before one is dropped.
let resets = 0
// A write is out. It is not held while the pinned list is read again, which may never end.
let isWriting = false
// The panel pinned or unpinned, and no list read since says so: Pin and Unpin would act on an old one.
let isPinsStale = false
// When Forget asked for its confirm, or a press on that was last refused as too soon, and how long a
// press after it is still part of one run of clicks: the confirm is drawn where Forget was.
let askedAt = 0
const DOUBLE_CLICK_MS = 500

function closeRow() {
  open = null
  gone = null
}

// The rows a list draws; null for the pinned list while it is not known.
function rowsOf(known: PanelNow, list: ListKey): PanelRow[] | null {
  if (list !== 'pinned') return known[list].rows

  return known.pins?.state === 'ready' ? known.pins.rows : null
}

// Closes the open row once its list does not hold it, or is not known any more: it would come back
// open, with an old text.
async function closeLost($: EngineInterface) {
  const shown = open
  if (shown === null) return
  const known = await read($, now)
  if (open === shown && !rowsOf(known, shown.list)?.some(one => one.id === shown.id)) open = null
}

/** Records a tool call of any agent. */
export async function recordNow($: EngineInterface, tool: string, input: unknown, ran: unknown) {
  const from = serverNameOf(tool) as string | null
  if (from === null) return
  serverName = from
  // The text shown is no longer what is stored.
  if (open !== null && changesEntry(tool, input, ran, open.id)) {
    open = null
    $.ui.invalidate('ui.render')
  }
  await update($, now, known => recordCall(known, tool, input, ran) as PanelNow)
  await closeLost($)
}

/** Back to an empty Overview, dropping answers still out. It never rejects. */
export async function resetNow($: EngineInterface) {
  closeRow()
  resets += 1
  pinsRead = null
  // The list is not known now, and the next read of it begins after any write that has ended.
  isPinsStale = false
  try {
    // An empty one is not written again: a write draws the desktop's pane again.
    if (JSON.stringify(await read($, now)) === JSON.stringify(EMPTY_NOW)) return
    await update($, now, () => EMPTY_NOW as PanelNow)
  } catch (error) {
    logError($, error)
  }
}

/** Shows a view, with no row open. It never rejects. */
export async function showView($: EngineInterface, view: PanelNow['view']) {
  closeRow()
  try {
    await update($, now, known => ({ ...known, view }))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

export async function viewOf($: EngineInterface) {
  return (await read($, now)).view
}

function logCall($: EngineInterface, tool: string) {
  $.ui.log(`total-recall panel: ${tool} failed`, { to: 'debug' })
}

// Calls a tool of the server the session's own total-recall tools come from. While that is unknown the
// plugin's is tried, then the standalone one, and the one that answers is kept: once it is known no
// other is tried, so a write is never sent twice. Rejects when none can be reached. A failure logs the
// tool's name only.
async function callServer($: EngineInterface, tool: string, args: Record<string, unknown>): Promise<McpToolResult> {
  const names = serverName === null ? ['plugin:total-recall:total-recall', 'total-recall'] : [serverName]
  let failure: unknown

  for (const name of names) {
    try {
      const answer = await $.mcp.call(name, tool, args)
      serverName ??= name
      if (answer.isError) logCall($, tool)

      return answer
    } catch (error) {
      failure = error
    }
  }
  logCall($, tool)
  throw failure
}

/** Marks the pinned list to be read, by the next `refreshPins` that finds it on show. */
export function owePins() {
  isPinsOwed = true
}

// Every page up to the cap. One that cannot be read fails the whole: a part would pass for the list.
// Null once a reset came between.
async function readPins($: EngineInterface, asked: number): Promise<PanelPins | null> {
  const pages: PanelRow[][] = []
  for (let offset = 0; offset < PINS_MAX; offset += PAGE) {
    let answer: McpToolResult
    try {
      answer = await callServer($, 'memory_list', { sticky: true, limit: PAGE, offset })
    } catch {
      return { state: 'unavailable' }
    }
    if (resets !== asked) return null
    const page = readPinsPage(answer) as PanelRow[] | null
    if (page === null) return { state: 'failed' }
    pages.push(page)
    // The answer's `total` is capped by the engine at the end of the page, so it tells nothing.
    if (page.length < PAGE) break
  }

  return pinsOf(pages) as PanelPins
}

// Reads until nothing is owed, or a reset came. The debt is taken as a read starts: one that arises
// meanwhile is paid by another read.
async function payPins($: EngineInterface, asked: number) {
  while ((await viewOf($)) === 'now' && (await isDocked($)) && isPinsOwed && resets === asked) {
    isPinsOwed = false
    const pins = await readPins($, asked)
    if (pins === null) return
    await update($, now, known => (resets === asked ? { ...known, pins } : known))
    if (resets !== asked) return
    // A read that began before a write leaves its debt, and does not show it.
    if (!isPinsOwed) isPinsStale = false
    await closeLost($)
    $.ui.invalidate('ui.render')
  }
}

/**
 * Reads the pinned list when it is owed and on show, one read at a time: a call while one is out
 * resolves with it, once the reads owed meanwhile are done too. It never rejects.
 */
export async function refreshPins($: EngineInterface, storage: string | null): Promise<void> {
  // The tools answer from another store there, and the view says so.
  if (!isPinsOwed || isFallbackStore(storage)) return pinsRead?.ended

  if (pinsRead === null) {
    pinsRead = { isAsked: true, ended: Promise.resolve() }
    pinsRead.ended = runPins($, pinsRead)
  } else {
    pinsRead.isAsked = true
  }

  return pinsRead.ended
}

async function runPins($: EngineInterface, mine: PinsRead) {
  const asked = resets
  // The view may have been opened just after the last look at it, so an ask is always looked at.
  while (mine.isAsked && pinsRead === mine) {
    mine.isAsked = false
    try {
      await payPins($, asked)
    } catch (error) {
      logError($, error)
    }
  }
  // After a reset another may be out.
  if (pinsRead === mine) pinsRead = null
}

// What an open row says once its entry was asked for; null when the entry is gone.
async function readRow($: EngineInterface, asked: OpenRow): Promise<OpenRow | null> {
  const message = (notice: string): OpenRow => ({ ...asked, state: 'message', notice })
  let answer: McpToolResult
  try {
    answer = await callServer($, 'memory_get', { id: asked.id })
  } catch {
    return message('not available here')
  }

  const found = readEntry(answer, asked.id)
  if (found.kind === 'gone') return null
  if (found.kind !== 'entry') return message('could not show this memory')

  return { ...asked, state: 'shown', type: found.type, project: found.project, text: found.text }
}

/** Opens a row, or closes it when it is the open one. It never rejects. */
export async function pressRow($: EngineInterface, list: ListKey, id: string) {
  const isOpen = open?.list === list && open.id === id
  closeRow()
  if (isOpen) return $.ui.invalidate('ui.render')

  // Taken before the first await: a second press finds it open.
  const asked: OpenRow = {
    list, id, state: 'reading', type: 'memory', project: null, text: '', notice: null, isConfirming: false,
  }
  open = asked

  try {
    const known = await read($, now)
    const row = rowsOf(known, list)?.find(one => one.id === id)
    if (open !== asked) return
    if (row) {
      asked.type = row.type
      asked.project = row.project
    }
    if (row?.isRemote) {
      asked.state = 'message'
      asked.notice = 'from the remote knowledge base; it cannot be opened here'
    }
    $.ui.invalidate('ui.render')
    if (row?.isRemote) return

    const answered = await readRow($, asked)
    if (open !== asked) return
    open = answered
    if (answered === null) {
      gone = list
      await update($, now, held => withoutId(held, id) as PanelNow)
    } else if (answered.state === 'shown') {
      // The list may hold an older text. A row closed or changed meanwhile takes nothing from this one.
      await update($, now, held =>
        (open === answered ? withText(held, id, answered.text, answered.project) : held) as PanelNow)
    }
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

// The open row when it is the memory `id` with its whole text on show: nothing else can be changed.
function actionable(id: string): OpenRow | null {
  return open?.id === id && open.state === 'shown' && open.type === 'memory' ? open : null
}

/** Forget's press: asks for the confirm, and deletes nothing. True when it now asks. It never rejects. */
export async function askForget($: EngineInterface, id: string): Promise<boolean> {
  const row = actionable(id)
  if (row === null || row.isConfirming || isWriting) return false

  try {
    const at = await $.clock.now()
    if (open !== row || row.isConfirming || isWriting) return false
    askedAt = at
    row.isConfirming = true
    row.notice = null
    $.ui.invalidate('ui.render')

    return true
  } catch (error) {
    logError($, error)

    return false
  }
}

/** Takes the confirm back: the sidebar it was asked in has closed. */
export function dropConfirm() {
  if (open !== null) open.isConfirming = false
}

type Action = Exclude<RowButton, 'forget'>
const ACTIONS: Record<Action, { tool: string; failed: string }> = {
  pin: { tool: 'memory_pin', failed: 'could not pin' },
  unpin: { tool: 'memory_unpin', failed: 'could not unpin' },
  confirm: { tool: 'memory_delete', failed: 'could not forget' },
}

// Whether the button pressed still applies: the drawing it was pressed in may be old.
async function applies($: EngineInterface, name: Action, row: OpenRow, at: number) {
  if (name === 'confirm') {
    if (!row.isConfirming) return false
    const isTooSoon = at - askedAt < DOUBLE_CLICK_MS
    // Each such press starts the wait again, so that no run of clicks gets through.
    if (isTooSoon) askedAt = at

    return !isTooSoon
  }
  const { pins } = await read($, now)

  return !isPinsStale && pins?.state === 'ready' && pins.ids.includes(row.id) === (name === 'unpin')
}

// Sends the write. `notice` is null when it was done, else what to say under the row; `isGone` is a
// delete that found nothing.
async function send($: EngineInterface, name: Action, id: string): Promise<{ notice: string | null; isGone: boolean }> {
  const { tool, failed } = ACTIONS[name]
  let answer: McpToolResult
  try {
    answer = await callServer($, tool, { id })
  } catch {
    // A missing tool, a lost server and a hook that refuses cannot be told apart.
    return { notice: `${failed} (not available here)`, isGone: false }
  }

  const wasThere = name === 'confirm' ? readDeleted(answer) as boolean | null : null
  if (wasThere !== null || isDone(tool, answer)) return { notice: null, isGone: wasThere === false }
  // An answer that is no error and says nothing was done, as while the engine is not ready.
  if (!answer.isError) logCall($, tool)

  return { notice: name === 'pin' ? pinNotice(answer) as string : failed, isGone: false }
}

/**
 * Pins, unpins or, for the confirm, deletes the open memory `id`, pressed at `at`: one write at a
 * time. True when the store changed; the pinned list is then read again, which this does not wait
 * for. It never rejects.
 */
export async function act(
  $: EngineInterface, name: Action, id: string, storage: string | null, at: number,
): Promise<boolean> {
  const row = actionable(id)
  if (row === null || isWriting || isFallbackStore(storage)) return false
  // Taken before the first await: two presses send one write.
  isWriting = true

  let isChanged = false
  try {
    if (!(await applies($, name, row, at)) || open !== row) return false
    if (name !== 'confirm') row.isConfirming = false

    const { notice, isGone } = await send($, name, id)
    isChanged = notice === null
    if (open === row) {
      row.notice = notice
      row.isConfirming = false
    }
    if (isChanged) {
      owePins()
      if (name === 'confirm') {
        if (open === row && isGone) gone = row.list
        // Also when it was closed and opened again meanwhile: its text is not stored any more.
        if (open?.id === id) open = null
        await update($, now, known => withoutId(known, id) as PanelNow)
      } else {
        isPinsStale = true
      }
      void refreshPins($, storage)
    }
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  } finally {
    isWriting = false
  }

  return isChanged
}

/** What the view draws, in a pane of `width` columns. */
export async function nowDrawing($: EngineInterface, width: number, store: Store): Promise<NowModel> {
  return nowModel({ now: await read($, now), open, gone, width, ...store }) as NowModel
}
