// hooks/panel/now.ts — the desktop sidebar's Now view: what the session recalled and stored, the open
// row, and the panel's own calls of the total-recall server. Its rules are in now-logic.js.
//
// The `now` atom is read and written in this file alone: the mod loader refuses an imported one.
// Memory text is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, McpToolResult } from 'claude-code'

import { logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by now-logic.test.js
import { EMPTY_NOW, changesEntry, nowModel, readEntry, recordCall, serverNameOf, withoutId } from './now-logic.js'
import type { NowModel } from './now-draw'
import type { ListKey, OpenRow, PanelNow, PanelSync } from '../../types'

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

function closeRow() {
  open = null
  gone = null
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
}

/** Back to an empty Overview, dropping answers still out. It never rejects. */
export async function resetNow($: EngineInterface) {
  closeRow()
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
    const rows = list === 'pinned' ? (known.pins?.state === 'ready' ? known.pins.rows : []) : known[list].rows
    const row = rows.find(one => one.id === id)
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
  // Neither the pinned list nor the buttons work yet, and nothing dead is drawn.
  model.lists = model.lists.filter(one => one.key !== 'pinned')
  for (const { rows } of model.lists) for (const row of rows) if (row.open) row.open.buttons = []

  return model
}
