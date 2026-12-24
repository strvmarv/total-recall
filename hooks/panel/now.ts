// hooks/panel/now.ts — the desktop sidebar's Now view: what the session recalled and stored, the open
// row, and the panel's own calls of the total-recall server. Its rules are in now-logic.js.
//
// The `now` atom is read and written in this file alone: the mod loader refuses an imported one.
// Memory text is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, McpToolResult } from 'claude-code'

import { isDocked, logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by now-logic.test.js
import { EMPTY_NOW, PAGE, PINS_MAX, changesEntry, isFallbackStore, nowModel, pinsOf, readEntry, readPinsPage, recordCall, serverNameOf, withoutId } from './now-logic.js'
import type { NowModel } from './now-draw'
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
// The read of the pinned list that is out, and whether another was asked for since it last looked.
let pinsRead: Promise<void> | null = null
let isPinsAsked = false
// Counts the resets: a read begun before one is dropped.
let resets = 0

function closeRow() {
  open = null
  gone = null
}

// The rows a list draws; null for the pinned list while it is not known.
function rowsOf(known: PanelNow, list: ListKey): PanelRow[] | null {
  if (list !== 'pinned') return known[list].rows

  return known.pins?.state === 'ready' ? known.pins.rows : null
}

// Closes the open row once its list no longer holds it, or it would come back open, with an old text.
async function closeLost($: EngineInterface) {
  if (open === null) return
  const known = await read($, now)
  if (open !== null && rowsOf(known, open.list)?.some(one => one.id === open!.id) === false) open = null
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

// Reads until nothing is owed. The debt is taken as a read starts: one that arises meanwhile is
// paid by another read.
async function payPins($: EngineInterface) {
  while ((await viewOf($)) === 'now' && (await isDocked($)) && isPinsOwed) {
    isPinsOwed = false
    const asked = resets
    const pins = await readPins($, asked)
    if (pins === null) continue
    await update($, now, known => (resets === asked ? { ...known, pins } : known))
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
  if (!isPinsOwed || isFallbackStore(storage)) return pinsRead ?? undefined

  isPinsAsked = true
  pinsRead ??= (async () => {
    // The view may have been opened just after the last look at it, so an ask is always looked at.
    while (isPinsAsked) {
      isPinsAsked = false
      try {
        await payPins($)
      } catch (error) {
        logError($, error)
      }
    }
    pinsRead = null
  })()

  return pinsRead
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
    }
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

/** What the view draws, in a pane of `width` columns. */
export async function nowDrawing($: EngineInterface, width: number, store: Store): Promise<NowModel> {
  const model = nowModel({ now: await read($, now), open, gone, width, ...store }) as NowModel
  // The buttons do nothing yet, and nothing dead is drawn.
  for (const { rows } of model.lists) for (const row of rows) if (row.open) row.open.buttons = []

  return model
}
