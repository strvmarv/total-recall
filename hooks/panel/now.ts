// hooks/panel/now.ts — the sidebar's Memory, Search and Stats views: what the session recalled and
// stored, the last search, the recall figures and the near-duplicates, the open row, and the panel's own
// calls of the total-recall server. The rules are in now-logic.js, search-logic.js and stats-logic.js.
//
// The `now`, `dups` and `search` atoms are read and written in this file alone: the mod loader refuses
// an imported one.
// Memory text is never logged, and nothing here reaches the model.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, McpToolResult } from 'claude-code'

import { isDocked, logError } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by now-logic.test.js
import { EMPTY_NOW, PAGE, PINS_MAX, changesEntry, isDone, isFallbackStore, nowModel, pinNotice, pinsOf, readDeleted, readEntry, readPinsPage, readStorage, recordCall, recordDup, recordResult, serverNameOf, drawable, withDupText, withResultText, withText, withoutDup, withoutId, withoutResult } from './now-logic.js'
// @ts-ignore: plain JavaScript without declarations, tested by stats-logic.test.js
import { hasReports, readHealth, readRecall, readScan, statsModel } from './stats-logic.js'
// @ts-ignore: plain JavaScript without declarations, tested by search-logic.test.js
import { EMPTY_SEARCH, kindsFor, readPanelSearch, readTranscripts, searchModel } from './search-logic.js'
import type { NowModel, RowButton } from './now-draw'
import { findEngine } from './engine'
import type { SearchModel } from './search-draw'
import type { ListKey, OpenRow, PanelDups, PanelEngine, PanelHealth, PanelNow, PanelPins, PanelRecall, PanelResult, PanelRow, PanelSearch, PanelSync, SearchKind, StatsModel } from '../../types'

/** What the panel knows of the store: the storage name the status line shows, and the engine's status. */
export type Store = { storage: string | null; hasStatus: boolean; sync: PanelSync | null; isTerminal: boolean; columns: number }
/** What the Stats view draws of the engine's status besides. */
export type StatsStore = Store & Pick<NonNullable<PanelEngine['status']>, 'reembed'>

const now = atom({ plugin: 'total-recall', key: 'now' } as const, EMPTY_NOW as PanelNow)
// The near-duplicate scan's result, apart from `now`: together they would be too large for one value.
const dups = atom({ plugin: 'total-recall', key: 'dups' } as const, null)
// The last search of the Search view, apart from the others for the same reason.
const search = atom({ plugin: 'total-recall', key: 'search' } as const, EMPTY_SEARCH as PanelSearch)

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
// The scan and the read of the recall figures that are out, at most one of each. A reset gives them up
// as it does the pinned list's: the answer of one that is not here any more is dropped.
let scanOut: object | null = null
let recallOut: object | null = null
// The read of the health figures that is out, and when the last one ended.
let healthOut: object | null = null
let healthAt: number | null = null
// The last one failed, so a press on Stats reads again.
let isHealthFailed = false
// The figures walk the data folder, so they are read less often than the rest.
const HEALTH_MS = 300_000
// The search that is out, the newest: an answer of an older one, or of one a reset gave up, is dropped.
let searchOut: object | null = null
// The whole texts of the results the panel holds itself, the remote and the session ones, by row id: a
// state value is limited in size.
let searchTexts = new Map<string, string>()
// The deletes and updates made while a search is out, which its answer may not know of. Null when none
// is out.
let lateChanges: ((known: PanelSearch) => PanelSearch)[] | null = null
// The most characters of a query that are kept and sent.
const QUERY_MAX = 2000
// A read of the recall figures, or of the storage name, is given up after this long, as its answer may never come. The server
// answers one call at a time, so it is longer than a duplicate scan keeps it: at most 200 memories
// embedded, over a second each where the embedder is a slow remote one.
const RECALL_MS = 300_000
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

// The rows a list holds; null for the pinned list and the duplicates while they are not known.
async function rowsOf($: EngineInterface, list: ListKey): Promise<PanelRow[] | null> {
  if (list === 'duplicates') {
    const found = await read($, dups)

    return found?.state === 'ready' ? found.groups.flat() : null
  }
  if (list === 'results') {
    const found = await read($, search)

    return found.state === 'ready' ? found.rows : null
  }
  const known = await read($, now)
  if (list !== 'pinned') return known[list].rows

  return known.pins?.state === 'ready' ? known.pins.rows : null
}

// Closes the open row once its list does not hold it, or is not known any more: it would come back
// open, with an old text.
async function closeLost($: EngineInterface) {
  const shown = open
  if (shown === null) return
  const rows = await rowsOf($, shown.list)
  if (open === shown && !rows?.some(one => one.id === shown.id)) open = null
}

// Takes an entry that is not stored any more out of every list. A group of two goes with it, and so
// does the other one's open row.
async function dropEntry($: EngineInterface, id: string) {
  lateChanges?.push(known => withoutResult(known, id) as PanelSearch)
  await update($, now, known => withoutId(known, id) as PanelNow)
  await update($, dups, known => withoutDup(known, id) as PanelDups | null)
  await update($, search, known => withoutResult(known, id) as PanelSearch)
  await closeLost($)
}

/** Records a tool call of any agent. */
export async function recordNow($: EngineInterface, tool: string, input: unknown, ran: unknown) {
  const from = serverNameOf(tool) as string | null
  if (from === null) return
  serverName = from
  // Before the first await: an answer stored meanwhile takes it in.
  lateChanges?.push(known => recordResult(known, tool, input, ran) as PanelSearch)
  // The text shown is no longer what is stored.
  if (open !== null && changesEntry(tool, input, ran, open.id)) {
    open = null
    $.ui.invalidate('ui.render')
  }
  await update($, now, known => recordCall(known, tool, input, ran) as PanelNow)
  await update($, dups, known => recordDup(known, tool, input, ran) as PanelDups | null)
  await update($, search, known => recordResult(known, tool, input, ran) as PanelSearch)
  await closeLost($)
}

// The duplicates go, and with them their open row, its confirm and the word that one was gone.
function closeDuplicate() {
  if (open?.list === 'duplicates' || gone === 'duplicates') closeRow()
}

/**
 * Drops the scan's result, and gives up a scan still out: at a reset, and once stored memories are
 * known to wait for a re-embed, as unlike vectors were or may have been compared. It never rejects.
 */
export async function dropScan($: EngineInterface) {
  closeDuplicate()
  scanOut = null
  try {
    // A scan begun meanwhile keeps its own word.
    if ((await read($, dups)) !== null) await update($, dups, known => (scanOut === null ? null : known))
  } catch (error) {
    logError($, error)
  }
}

// Drops the last search, its texts and the search still out. It never rejects.
async function dropSearch($: EngineInterface) {
  searchOut = null
  searchTexts = new Map()
  lateChanges = null
  try {
    // A search begun meanwhile keeps its own word.
    if (JSON.stringify(await read($, search)) === JSON.stringify(EMPTY_SEARCH)) return
    await update($, search, known => (searchOut === null ? (EMPTY_SEARCH as PanelSearch) : known))
  } catch (error) {
    logError($, error)
  }
}

/** Back to an empty Overview, dropping answers still out. It never rejects. */
export async function resetNow($: EngineInterface) {
  closeRow()
  resets += 1
  pinsRead = null
  recallOut = null
  healthOut = null
  healthAt = null
  isHealthFailed = false
  // The list is not known now, and the next read of it begins after any write that has ended.
  isPinsStale = false
  await dropScan($)
  await dropSearch($)
  try {
    // An empty one is not written again: a write draws the pane again.
    if (JSON.stringify(await read($, now)) === JSON.stringify(EMPTY_NOW)) return
    await update($, now, () => EMPTY_NOW as PanelNow)
  } catch (error) {
    logError($, error)
  }
}

/** Shows a view, with no row open. It never rejects. */
export async function showView($: EngineInterface, view: PanelNow['view']) {
  closeRow()
  if (view === 'stats' && isHealthFailed) healthAt = null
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
async function callServer(
  $: EngineInterface, tool: string, args: Record<string, unknown>, options?: { asApp: true },
): Promise<McpToolResult> {
  const names = serverName === null ? ['plugin:total-recall:total-recall', 'total-recall'] : [serverName]
  let failure: unknown

  for (const name of names) {
    try {
      const answer = await $.mcp.call(name, tool, args, options)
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

// Whether the view on show draws from the pinned list: Stats marks the pinned ones of a scan's result,
// and Search offers Pin or Unpin on a result.
async function showsPins($: EngineInterface) {
  const view = await viewOf($)
  if (view === 'search') {
    const found = await read($, search)

    // Only a memory has Pin and Unpin.
    return found.state === 'ready' && found.rows.some(row => row.type === 'memory')
  }

  return view === 'now' || (view === 'stats' && (await read($, dups))?.state === 'ready')
}

// Reads until nothing is owed, or a reset came. The debt is taken as a read starts: one that arises
// meanwhile is paid by another read.
async function payPins($: EngineInterface, asked: number) {
  while ((await showsPins($)) && (await isDocked($)) && isPinsOwed && resets === asked) {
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

async function askRecall($: EngineInterface): Promise<PanelRecall> {
  let answer: McpToolResult
  try {
    answer = await callServer($, 'eval_report', { days: 7 })
  } catch {
    return { state: 'unavailable' }
  }

  return readRecall(answer) as PanelRecall
}

// What `ask` answers, or null once it has taken too long; a later answer is then dropped.
function inTime<T>($: EngineInterface, ask: () => Promise<T>) {
  return new Promise<T | null>((resolve, reject) => {
    const limit = $.clock.after(RECALL_MS, () => resolve(null))
    ask().then(resolve, reject).finally(() => limit.cancel())
  })
}

async function askStorage($: EngineInterface): Promise<string | null> {
  try {
    return readStorage(await callServer($, 'status', {})) as string | null
  } catch {
    return null
  }
}

/** The storage name the session's server gives now, or null when it gives none in time. */
export async function serverStorage($: EngineInterface): Promise<string | null> {
  return inTime($, () => askStorage($))
}

/**
 * Reads the recall figures while Stats is on show, where the store has them: one read at a time. It
 * never rejects, and one given up leaves the figures as they were.
 */
export async function refreshRecall($: EngineInterface, storage: string | null): Promise<void> {
  if (recallOut !== null || !hasReports(storage)) return
  // Taken before the first await: two triggers start one read.
  const mine = {}
  recallOut = mine

  try {
    if ((await viewOf($)) !== 'stats' || !(await isDocked($)) || recallOut !== mine) return
    const recall = await inTime($, () => askRecall($))
    if (recall === null) return
    // The same figures again change nothing, and then nothing is drawn again.
    await update($, now, known =>
      (recallOut !== mine || JSON.stringify(known.recall) === JSON.stringify(recall) ? known : { ...known, recall }))
  } catch (error) {
    logError($, error)
  } finally {
    // After a reset another may be out.
    if (recallOut === mine) recallOut = null
  }
}

async function askScan($: EngineInterface): Promise<PanelDups> {
  let answer: McpToolResult
  try {
    answer = await callServer($, 'insights', {})
  } catch {
    return { state: 'unavailable' }
  }

  return readScan(answer, await $.clock.now()) as PanelDups
}

// Stores what the scan `mine` came to, unless a reset gave it up.
async function keepScan($: EngineInterface, mine: object, found: PanelDups) {
  await update($, dups, known => (scanOut === mine ? found : known))
  $.ui.invalidate('ui.render')
}

/**
 * Looks for near-duplicates, one scan at a time. The server embeds the memories anew and answers
 * nothing else meanwhile, so only a press starts one. It never rejects.
 */
export async function scan($: EngineInterface, storage: string | null): Promise<void> {
  if (scanOut !== null || !hasReports(storage)) return
  // Taken before the first await: two presses start one scan.
  const mine = {}
  scanOut = mine

  try {
    closeDuplicate()
    await keepScan($, mine, { state: 'scanning' })
    const found = await askScan($)
    await keepScan($, mine, found)
    if (scanOut !== mine || found.state !== 'ready') return
    owePins()
    void refreshPins($, storage)
  } catch (error) {
    logError($, error)
    // A result that could not be stored must not leave the view looking for ever.
    await keepScan($, mine, { state: 'failed' }).catch(again => logError($, again))
  } finally {
    if (scanOut === mine) scanOut = null
  }
}

type Found = { state: PanelSearch['state']; notice?: string; rows?: PanelResult[]; texts?: Map<string, string> }

async function askSearch($: EngineInterface, kind: SearchKind, query: string): Promise<Found> {
  let answer: McpToolResult
  try {
    // Only the panel's own tool is kept from the model. An older server lacks it, and the panel never
    // searches with the model's tools, which would be recorded.
    answer = kind === 'session'
      ? await callServer($, 'transcript_search', { query, scope: 'all', top_k: 10 })
      : await callServer($, 'panel_search', { query, kind }, { asApp: true })
  } catch {
    return { state: 'unavailable' }
  }

  return (kind === 'session' ? readTranscripts(answer) : readPanelSearch(answer)) as Found
}

/**
 * Searches for `query` with the choice made, replacing a search still out. A blank one does nothing.
 * It never rejects.
 */
export async function runSearch($: EngineInterface, query: string, storage: string | null): Promise<void> {
  if (query.trim() === '' || isFallbackStore(storage)) return

  try {
    // The cut must not leave half of a surrogate pair.
    const cut = (drawable(query) as string).slice(0, QUERY_MAX).replace(/[\ud800-\udbff]$/, '')
    await startSearch($, (await read($, search)).kind, cut, storage)
  } catch (error) {
    logError($, error)
  }
}

/** Makes the choice, and searches again for what was searched. It never rejects. */
export async function setKind($: EngineInterface, kind: SearchKind, storage: string | null): Promise<void> {
  try {
    const { query } = await read($, search)
    if (query === '' || isFallbackStore(storage)) await update($, search, known => ({ ...known, kind }))
    else await startSearch($, kind, query, storage)
  } catch (error) {
    logError($, error)
  }
}

async function startSearch($: EngineInterface, asked: SearchKind, query: string, storage: string | null) {
  const kind = (kindsFor(storage) as [SearchKind, string][]).some(([key]) => key === asked) ? asked : 'memory'
  // Taken before the first await: the newest search is the one whose answer counts.
  const mine = {}
  searchOut = mine
  searchTexts = new Map()
  if (open?.list === 'results' || gone === 'results') closeRow()
  const changes: ((known: PanelSearch) => PanelSearch)[] = []
  lateChanges = changes
  const store = async (found: Found) => {
    await update($, search, known => {
      if (searchOut !== mine) return known
      const answered: PanelSearch = {
        kind, query, state: found.state, notice: found.notice ?? null, rows: found.rows ?? [], older: [],
      }

      return changes.reduce((held, change) => change(held), answered)
    })
    $.ui.invalidate('ui.render')
  }

  try {
    await store({ state: 'searching' })
    const found = await askSearch($, kind, query)
    if (searchOut !== mine) return
    searchTexts = found.texts ?? new Map()
    await store(found)
    if (searchOut !== mine || found.state !== 'ready') return
    owePins()
    void refreshPins($, storage)
  } catch (error) {
    logError($, error)
    // A result that could not be stored must not leave the view searching for ever.
    await store({ state: 'failed' }).catch(again => logError($, again))
  } finally {
    // A newer search keeps its own.
    if (lateChanges === changes) lateChanges = null
  }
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
    const row = (await rowsOf($, list))?.find(one => one.id === id)
    if (open !== asked) return
    // A result is opened only from the results on show: its text may be held for them alone.
    if (list === 'results' && !row) {
      open = null

      return
    }
    if (row) {
      asked.type = row.type
      asked.project = row.project
    }
    // The search returned these whole.
    if (list === 'results' && (row?.isRemote || row?.type === 'session')) {
      const text = searchTexts.get(id)
      asked.state = text === undefined ? 'message' : 'shown'
      asked.text = text ?? ''
      asked.notice = text === undefined ? 'could not show this result' : null

      return $.ui.invalidate('ui.render')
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
      await dropEntry($, id)
    } else if (answered.state === 'shown') {
      // The list may hold an older text. A row closed or changed meanwhile takes nothing from this one.
      await update($, now, held =>
        (open === answered ? withText(held, id, answered.text, answered.project) : held) as PanelNow)
      await update($, dups, held =>
        (open === answered ? withDupText(held, id, answered.text) : held) as PanelDups | null)
      await update($, search, held =>
        (open === answered ? withResultText(held, id, answered.text, answered.project) : held) as PanelSearch)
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
        await dropEntry($, id)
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

// What `panel stats` answers of the project of `dir`, or null while the engine is not downloaded yet.
async function askHealth($: EngineInterface, dir: string): Promise<PanelHealth | null> {
  try {
    const found = await findEngine($)
    if (found.state === 'missing') return null
    if (found.state !== 'ready') return { state: 'failed' }
    const ran = await $.process.run([found.path, 'panel', 'stats', '--json', '--project-dir', dir], {
      timeoutMs: 10000,
    })

    return ran.exitCode === 0 ? (readHealth(ran.stdout) as PanelHealth) : { state: 'unavailable' }
  } catch (error) {
    logError($, error)

    return { state: 'failed' }
  }
}

/**
 * Reads the health figures while Stats is on show, where the store has them: one read at a time, and
 * not again for five minutes. It never rejects.
 */
export async function refreshHealth($: EngineInterface, storage: string | null, dir: string): Promise<void> {
  if (healthOut !== null || !hasReports(storage)) return
  // Taken before the first await: two triggers start one read.
  const mine = {}
  healthOut = mine

  try {
    if ((await viewOf($)) !== 'stats' || !(await isDocked($)) || healthOut !== mine) return
    if (healthAt !== null && (await $.clock.now()) - healthAt < HEALTH_MS) return
    const health = await askHealth($, dir)
    if (health === null || healthOut !== mine) return
    const at = await $.clock.now()
    // A reset during that wait must not leave the next session waiting.
    if (healthOut !== mine) return
    healthAt = at
    isHealthFailed = health.state === 'failed'
    await update($, now, (known) => {
      // A read that failed leaves the figures of an earlier one.
      const isKept = health.state === 'failed' && known.health?.state === 'ready'
      return healthOut !== mine || isKept || JSON.stringify(known.health) === JSON.stringify(health)
        ? known
        : { ...known, health }
    })
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  } finally {
    // After a reset another may be out.
    if (healthOut === mine) healthOut = null
  }
}

/** What the Memory view draws, in a pane of `width` columns. */
export async function nowDrawing($: EngineInterface, width: number, store: Store): Promise<NowModel> {
  return nowModel({ now: await read($, now), open, gone, width, ...store }) as NowModel
}

/** What the Search view draws, in a pane of `width` columns. */
export async function searchDrawing($: EngineInterface, width: number, store: Store): Promise<SearchModel> {
  const { pins } = await read($, now)

  return searchModel({ search: await read($, search), pins, open, gone, width, ...store }) as SearchModel
}

/** What the Stats view draws, in a pane of `width` columns. */
export async function statsDrawing($: EngineInterface, width: number, store: StatsStore): Promise<StatsModel> {
  return statsModel({
    now: await read($, now), dups: await read($, dups), open, gone, width, at: await $.clock.now(), ...store,
  }) as StatsModel
}
