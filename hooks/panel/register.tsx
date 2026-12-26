// hooks/panel/register.tsx — the panel mod: a docked sidebar where the terminal has room, one line
// above the prompt where it has not, and /total-recall-panel. The terminal and the desktop app's
// Code tab dock the sidebar; another surface is drawn the bar.
//
// hooks/hooks.json names it in `modules`. This file, now.ts (the Memory, Search and Stats views' state and
// calls), sync.ts, archive.ts and review.ts (the Sync view's), agents.ts (the RUNNING section's record and reads) and
// pane.ts touch the mod API; the rules are in logic.js, now-logic.js, search-logic.js, stats-logic.js,
// sync-logic.js, archive-logic.js, review-logic.js and agents-logic.js, and the sidebar is drawn by draw.tsx, now-draw.tsx,
// search-draw.tsx, stats-draw.tsx, sync-draw.tsx and review-draw.tsx. A Claude Code build without mod support ignores it.
//
// Nothing here blocks or rewrites anything, adds to the model's context, or waits on the engine
// before letting a prompt through. A failure logs its name to the debug log and nothing else. The
// model is asked only the fixed prompts of the Compact and Review buttons, when one is pressed.
import { atom, read, update } from 'claude-code'
import type { Elements, EngineInterface, Register, Timer } from 'claude-code'

import { hideAtPrompt, keepBackground, markStretch, noteTurnEnd, readAgents, readIfUnread, resetRunning, runningModel, tickAgents } from './agents'
import { archiveRunState, dropArchiveConfirm, keepArchiveMarker, pressTurnOff, recoverArchive, resetArchive, runArchiveJob } from './archive'
import { drawCard, drawSidebar } from './draw'
import type { SidebarViews } from './draw'
import { findEngine } from './engine'
import { act, askForget, dropConfirm, dropScan, nowDrawing, owePins, pressRow, recordNow, refreshHealth, refreshPins, refreshRecall, resetNow, runSearch, scan, searchDrawing, serverStorage, setKind, showView, statsDrawing, viewOf } from './now'
import { drawNow } from './now-draw'
import type { NowPress, RowButton } from './now-draw'
import { drawSearch } from './search-draw'
import { drawStats } from './stats-draw'
import { dropReviewConfirm, isReviewUnavailable, pressAnswer, pressPage, pressRow as pressReviewRow, resetReview, reviewDrawing } from './review'
import { drawReview } from './review-draw'
import { addressOf, dropLeaveConfirm, endSetup, isJoinedRead, isSyncUnavailable, noteAddress, oweReviewRead, pressLeave, refreshSyncTab, resetSyncTab, setSyncEnding, startSetup, startSyncRun, syncDrawing } from './sync'
import type { SetupKind } from './sync'
import { drawSync } from './sync-draw'
// @ts-ignore: plain JavaScript without declarations, tested by sync-logic.test.js
import { setupArgv, setupEnding } from './sync-logic.js'
import { PANE, isDocked, logError, ourPane } from './pane'

// @ts-ignore: plain JavaScript without declarations, tested by logic.test.js
import { ENGINE_WAIT_LONG, barText, canDock, canDrawBars, canScroll, cardText, choiceOnClose, countAfter, counterOf, followsStorage, hasSidebarButton, isBarShown, isDue, isIssuesDue, isIssuesOn, isPullsOn, isStale, isTaskTool, isTrafficOff, issuesMoreOf, issuesOf, issuesPath, movesMemories, needsGh, paneWanted, parseChoice, parseStatus, repoOf, reviewPrompt, sessionServer, sidebarModel, statusArgv, statusListOf, syncEndText, tasksAfter, trackStall, usageBars, versionFrom, withStorage } from './logic.js'
// @ts-ignore: plain JavaScript without declarations, tested by agents-logic.test.js
import { isPersonPrompt } from './agents-logic.js'
// @ts-ignore: plain JavaScript without declarations, tested by now-logic.test.js
import { changesPins, labelWidthOf } from './now-logic.js'
import type { PanelChoice, PanelEngine, PanelIssue, PanelIssues, PanelMore, PanelNow, PanelServer, PanelTask, PanelUsage, SearchKind } from '../../types'

const counts = atom({ plugin: 'total-recall', key: 'counts' } as const, { searches: 0, used: 0, stored: 0 })
const engine = atom({ plugin: 'total-recall', key: 'engine' } as const, null)
// The choice lives in `$.store`; this copy redraws the bar when it changes.
const choice = atom({ plugin: 'total-recall', key: 'choice' } as const, null)
const tasks = atom({ plugin: 'total-recall', key: 'tasks' } as const, [] as PanelTask[])
const server = atom({ plugin: 'total-recall', key: 'server' } as const, null)
// The open issues of the session's repository, and the directory they were read for.
const issues = atom({ plugin: 'total-recall', key: 'issues' } as const, null)
// Its open pull requests, kept the same way, each under its own clock.
const pulls = atom({ plugin: 'total-recall', key: 'pulls' } as const, null)
// What Claude Code last said of the context window and the account's limits.
const usage = atom({ plugin: 'total-recall', key: 'usage' } as const, null)

const USAGE = 'Usage: /total-recall-panel sidebar | line | off | status'
const SHOWN = {
  sidebar: 'Showing the sidebar.',
  line: 'Showing the line bar.',
  off: 'The panel is off.',
}
const NO_DOCK = 'The sidebar needs the fullscreen layout and at least 110 columns.'
const NO_DOCK_DESKTOP = 'This app cannot dock the sidebar here.'
// What a terminal too narrow for the sidebar says where the desktop app shows it: closing the pane
// there would take the desktop's sidebar with it.
const IN_DESKTOP = 'total-recall: the sidebar is shown in the desktop app'
// The columns the sidebar's pane asks for.
const PANE_COLUMNS = 34
// When gh gives nothing, the lists are asked of GitHub without a login: a name and a time limit, nothing else.
const GITHUB_HEADERS = { 'User-Agent': 'total-recall-panel', Accept: 'application/vnd.github+json' }
const ISSUES_TIMEOUT_MS = 5000
const GIT_TIMEOUT_MS = 5000
const GH_TIMEOUT_MS = 10000
// The agents are read, and a running archive job's marker is written again, this long after a session's
// end, once the next session has taken its place.
const NEXT_SESSION_MS = 1000
// A missing engine is looked for again this often, for half an hour: longer than the server keeps
// trying to download it.
const ENGINE_RETRY_MS = 10000
const ENGINE_RETRIES = 180
// A running server has followed a join, start or leave after this long.
const FOLLOW_MS = 15000
// What the Compact button asks of the model: fixed, with nothing from memory in it.
const COMPACT_PROMPT = 'Compact the total-recall hot tier: run /total-recall:commands compact.'

// All are lost on a reload, which raises `session.start` again.
// A person is there: at a terminal prompt, or at an app attached to draw.
let isInteractive = false
// A run was left out because the panel was off.
let isSkipped = false
// The build takes a box that scrolls. Unknown is no: a box it refuses empties the pane.
let isScrolling = false
// The next look for a missing engine, and how many have been asked for.
let engineRetry: Timer | null = null
let engineRetries = 0
let isRefreshing = false
// The run at a session's end came to nothing: ask again, however recent the last answer is.
let isOwed = false
// Memories were moved, or Compact was pressed: read at the end of a turn of the main loop.
let isReadDue = false
// Review was pressed: a read is forced at the end of a turn of the main loop.
let isReviewDue = false
// A read asked for however recent the last answer is. A run already in flight may have read too
// early, so it does not spend this: another run follows it.
let isForcedDue = false
// A `sync now` of the panel's is out.
let isSyncing = false
// A join, start or leave of the panel's is out, until its process ends: a reset does not end it.
let isSettingUp = false
// The two lists read from GitHub: the open issues and the open pull requests. Each has its setting
// (as the module was loaded with it), a flag that it is being read (another trigger waits for the
// next), and its last read, kept here as well because /clear and /resume empty `$.state`.
type ListKind = 'issue' | 'pull'
const LIST_KINDS: ListKind[] = ['issue', 'pull']
const isEnabled: Record<ListKind, boolean> = { issue: true, pull: true }
const isReading: Record<ListKind, boolean> = { issue: false, pull: false }
const latestList: Record<ListKind, PanelIssues | null> = { issue: null, pull: null }
// The last answer, kept here as well: /clear and /resume empty `$.state` once `session.end` has
// run, which may be before or after the answer asked for there arrives.
let latest: PanelEngine | null = null
// What the last `session_start` said of the server, kept here for the same reason: the server
// process outlives a /clear or a /resume.
let latestServer: PanelServer | null = null
// The ask of the server's storage name that is out. Whatever makes its answer old sets null: a reset,
// and a newer `session_start`.
let storageOut: object | null = null
// The account's limits, which also outlive one. The context fill does not.
let latestLimits: PanelUsage['rateLimits'] = []
// The plugin's own version, for the foot of the sidebar. A reload starts the session again and reads it.
let pluginVersion: string | null = null
// Moved on by whatever makes a reading older than it: a read still out is then dropped.
let usageTurn = 0
let isDrawingBars = false
// A drawing may write no state, so what one learns is kept here; a reload draws again. `seen` is
// the layout and width each surface that docks a pane last drew at, a desktop app's perhaps unsaid,
// and `failedAt` the width an open came to nothing at.
type Docking = 'terminal' | 'desktop'
type Seen = { surface?: 'desktop'; isFullscreen?: boolean; columns?: number }
const seen: Record<Docking, Seen | null> = { terminal: null, desktop: null }
const failedAt: Record<Docking, number | null> = { terminal: null, desktop: null }
// Whether the terminal has drawn the pane docked itself. With a desktop attached as well, a pane
// that is placed may be the desktop's alone, so the terminal's bar goes by this.
let isDockedAtTerminal = false
let isOpening = false
// The first-time card is up from the first open ever until `Got it`, `Bar` or the session's end;
// `isCardSeen` once it has been drawn in the dock.
let isCardUp = false
let isCardSeen = false
// One timer while the choice is not off, pane or no pane: it watches for a stalled sync, and keeps a
// docked sidebar's ages and status fresh. A reload stops it, and the session start it raises starts one.
let minute: Timer | null = null
// Its ticks, which measure how long a sync has stayed overdue: time asleep brings none.
let ticks = 0
// The watch on an overdue sync, as trackStall keeps it; `isTried` once its confirming read is asked for.
let stall: { lastSuccess: number; since: number; wait: number; isStalled: boolean; isTried?: boolean } | null = null

// The engine's status of the project of `dir`. Rejects when a run cannot start or finish.
async function runStatus($: EngineInterface, dir: string, flags: readonly string[]) {
  const found = await findEngine($)
  if (found.state !== 'ready') return { state: found.state, stdout: '' }

  // Not from the plugin's directory: the engine resolves a relative TOTAL_RECALL_HOME against it.
  const ran = await $.process.run([found.path, 'panel', 'status', ...flags, '--project-dir', dir], {
    timeoutMs: 10000,
  })

  return ran.exitCode === 0
    ? { state: 'ready' as const, stdout: ran.stdout }
    : { state: 'failed' as const, stdout: '' }
}

// What the bar draws from. A failure drops the values of an earlier answer.
async function askEngine($: EngineInterface, dir: string): Promise<Omit<PanelEngine, 'dir' | 'at'>> {
  try {
    const answer = await runStatus($, dir, ['--json'])
    if (answer.state !== 'ready') return { state: answer.state, status: null }

    const status = parseStatus(answer.stdout)

    return status === null ? { state: 'failed', status: null } : { state: 'ready', status }
  } catch (error) {
    logError($, error)

    return { state: 'failed', status: null }
  }
}

// The last answer about `dir`, or null: pins of another directory's project are never shown. The
// state copy redraws the bar; `latest` stands in once it is emptied.
async function lastAnswer($: EngineInterface, dir: string) {
  const last = (await read($, engine)) ?? latest

  return last?.dir === dir ? last : null
}

// The last read of a list for `dir`, or null: another directory's repository is never shown. The
// state copy redraws the sidebar; `latestList` stands in once it is emptied.
async function storedList($: EngineInterface, dir: string, kind: ListKind) {
  // The state library reads an atom named at the call, so each kind has its own call.
  const held = kind === 'pull' ? await read($, pulls) : await read($, issues)
  const last = (held ?? latestList[kind]) as PanelIssues | null

  return last?.dir === dir ? last : null
}

// A setting turned off hides what an earlier load of the module read: the stored list outlives a reload.
async function lastList($: EngineInterface, dir: string, kind: ListKind) {
  return isEnabled[kind] ? await storedList($, dir, kind) : null
}

// What switches network traffic off in the environment, as the engine reads it. Each name is spelled
// out, because the module's variables are read off its source.
async function isTrafficSwitchedOff($: EngineInterface) {
  return isTrafficOff([
    await $.env.get('TOTAL_RECALL_NO_UPDATE_CHECK'),
    await $.env.get('CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC'),
  ])
}

type IssuesRead = { issues: PanelIssue[] | null; more: PanelMore | null }
const NO_ISSUES: IssuesRead = { issues: null, more: null }

// What a search answer lists, and how many open ones of its kind it leaves out.
function listOf(text: string, repo: string, kind: ListKind): IssuesRead {
  const listed = issuesOf(text, repo, kind)

  return { issues: listed, more: listed === null ? null : issuesMoreOf(text, repo, listed.length, kind) }
}

// The list with its status marks, through `gh` when it is installed and signed in; null when it cannot
// be had that way, which sends the read to the search.
async function readMarked($: EngineInterface, repo: string, kind: ListKind): Promise<IssuesRead | null> {
  const argv = statusArgv(repo, kind)
  if (argv === null) return null
  try {
    const answer = await $.process.run(argv, { cwd: $.plugin.root, timeoutMs: GH_TIMEOUT_MS })

    return answer.exitCode === 0 ? statusListOf(answer.stdout, repo, kind) : null
  } catch (error) {
    logError($, error)

    return null
  }
}

// The open issues (or pull requests) of the repository of `dir`, none when there are none to show: no
// GitHub origin, none open, a repository neither the search nor `gh` can read, or an answer that is not
// one. Rejects when a run or the request cannot be made. Git and `gh` are run by argument vector from
// the plugin's directory, so one in the project's own is never found; the origin is read, never logged.
async function readList($: EngineInterface, dir: string, kind: ListKind): Promise<IssuesRead> {
  const remote = await $.process.run(['git', '-C', dir, 'remote', 'get-url', 'origin'], {
    cwd: $.plugin.root,
    timeoutMs: GIT_TIMEOUT_MS,
  })
  if (remote.exitCode !== 0) return NO_ISSUES
  const repo = repoOf(remote.stdout)
  const path = repo === null ? null : issuesPath(repo, kind)
  if (repo === null || path === null) return NO_ISSUES

  const marked = await readMarked($, repo, kind)
  if (marked !== null) return marked

  const answer = await $.http.fetch(`https://api.github.com/${path}`, {
    headers: GITHUB_HEADERS,
    timeoutMs: ISSUES_TIMEOUT_MS,
  })
  if (answer.ok) return listOf(answer.text, repo, kind)
  // A repository the search cannot see, or limits: `gh` may be logged in with access to it.
  if (!needsGh(answer.status)) return NO_ISSUES
  // Pinned to github.com, so a GH_HOST for an Enterprise server never answers for this repository's name.
  const viaGh = await $.process.run(['gh', 'api', '--hostname', 'github.com', path], {
    cwd: $.plugin.root,
    timeoutMs: GH_TIMEOUT_MS,
  })

  return viaGh.exitCode === 0 ? listOf(viaGh.stdout, repo, kind) : NO_ISSUES
}

// Reads a list when it is due: its setting is on, nothing in the environment switches traffic off, and
// the sidebar is the choice and docked. What costs a store read or a question to the surface comes
// last, so that a prompt between two reads asks neither. Whatever comes of a read, the next waits as
// long. Callers do not await it, so it never rejects, and a read already out is not started twice.
async function refreshList($: EngineInterface, kind: ListKind) {
  if (!isInteractive || !isEnabled[kind] || isReading[kind]) return
  // Taken before the first await: two triggers start one read.
  isReading[kind] = true
  let readDir: string | null = null

  try {
    // Taken before the read, so that a move to another directory while it runs is not mistaken for this one.
    const dir = await $.session.root()
    if (!isIssuesDue((await storedList($, dir, kind))?.at, await $.clock.now())) return
    if (await isTrafficSwitchedOff($)) return
    if ((await chosen($)) !== 'sidebar' || !(await isDocked($))) return

    readDir = dir
    let found = NO_ISSUES
    try {
      found = await readList($, dir, kind)
    } catch (error) {
      logError($, error)
    }
    const listRead: PanelIssues = { dir, issues: found.issues, more: found.more, at: await $.clock.now() }
    latestList[kind] = listRead
    if (kind === 'pull') await update($, pulls, () => listRead)
    else await update($, issues, () => listRead)
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  } finally {
    isReading[kind] = false
  }

  // A move to another directory while the read was out was dropped at the gate: look again now.
  if (readDir === null) return
  try {
    if ((await $.session.root()) !== readDir) void refreshList($, kind)
  } catch (error) {
    logError($, error)
  }
}

// Both lists are started, neither awaiting the other: a slow or failing read of one never holds back
// the other, and a refresh never rejects.
function refreshLists($: EngineInterface) {
  for (const kind of LIST_KINDS) void refreshList($, kind)
}

async function lastServer($: EngineInterface) {
  return (await read($, server)) ?? latestServer
}

// The storage name the status line shows: the session's own word of it before the engine's.
async function storageName($: EngineInterface): Promise<string | null> {
  const told = await lastServer($)
  if (told?.storage) return told.storage

  return (await lastAnswer($, await $.session.root()))?.status?.storage ?? null
}

// Reads the pinned list where it is owed and on show. Callers do not await it, so it
// never rejects.
async function readPinned($: EngineInterface) {
  try {
    await refreshPins($, await storageName($))
  } catch (error) {
    logError($, error)
  }
}

// Reads the recall and health figures where Stats is on show. As readPinned, it never rejects.
async function readRecalled($: EngineInterface) {
  try {
    const storage = await storageName($)
    await Promise.all([refreshRecall($, storage), refreshHealth($, storage, await $.session.root())])
  } catch (error) {
    logError($, error)
  }
}

// A press on a view button. Memory reads the pinned list anew, also when it is the view already: that is
// how a read that failed is tried again. Stats does the same with all it shows but the duplicates,
// which are looked for on their own button; the pinned list is read there once they have a result.
async function pressView($: EngineInterface, view: PanelNow['view']) {
  dropLeaveConfirm()
  await showView($, view)
  await dropArchiveConfirm($)
  if (view === 'overview') return
  dropReviewConfirm()
  if (view === 'sync') {
    oweReviewRead()

    return void refreshSyncTab($)
  }
  if (view === 'stats') {
    forceRead($)
    void readRecalled($)
  }
  owePins()
  await readPinned($)
}

// A press on the duplicates' button, which may come from a drawing older than the last status: no scan
// while stored memories wait for a re-embed. That is the store's, whatever directory was asked about,
// and is looked at last. It never rejects.
async function pressScan($: EngineInterface) {
  try {
    const storage = await storageName($)
    const last = (await read($, engine)) ?? latest
    if (last?.status?.reembed !== true) await scan($, storage)
  } catch (error) {
    logError($, error)
  }
}

// Enter in the Search view's field. It never rejects.
async function pressSearch($: EngineInterface, query: string) {
  try {
    await runSearch($, query, await storageName($))
  } catch (error) {
    logError($, error)
  }
}

// A pick of what to search. It never rejects.
async function pressKind($: EngineInterface, kind: SearchKind) {
  try {
    await setKind($, kind, await storageName($))
  } catch (error) {
    logError($, error)
  }
}

// A press on a button of the open row. It never rejects.
async function pressAction($: EngineInterface, name: RowButton, id: string) {
  try {
    if (name === 'forget') await askForget($, id)
    else {
      // Read first: what else the press waits for must not count as time between two clicks.
      const at = await $.clock.now()
      if (await act($, name, id, await storageName($), at)) forceRead($)
    }
  } catch (error) {
    logError($, error)
  }
}

// A press on a button under a review row. The counts may have moved with it. It never rejects.
async function pressReviewAnswer($: EngineInterface, key: string, action: string) {
  try {
    // Read first: what else the press waits for must not count as time between two clicks.
    const at = await $.clock.now()
    if (!(await pressAnswer($, key, action, at))) return
    void refreshSyncTab($)
    forceRead($)
  } catch (error) {
    logError($, error)
  }
}

// A press on the archive's Turn off. It never rejects.
async function pressArchiveOff($: EngineInterface) {
  try {
    // Read first: what else the press waits for must not count as time between two clicks.
    await pressTurnOff($, await $.clock.now())
  } catch (error) {
    logError($, error)
  }
}

// `session.start` is raised on a load and a reload, not on /clear or /resume. The warnings an earlier
// load left in the state are dropped, and the storage name stays. It never rejects.
async function dropWarnings($: EngineInterface) {
  try {
    const kept = await read($, server)
    // A `session_start` recorded while this waits is newer than what was kept.
    if (kept === null || latestServer !== null) return

    latestServer = { storage: kept.storage, isFallback: false, isRetrievalDropped: false, isSelfTestFailed: false }
    await update($, server, () => latestServer)
  } catch (error) {
    logError($, error)
  }
}

// Asks the server for its storage name where it may have changed under the panel: it follows the
// configuration, which anyone may edit. `reported` is the engine's word, used while nothing is held.
// One ask at a time; a failed one leaves what was held. Callers do not await it, so it never rejects.
async function followStorage($: EngineInterface, reported: string | null) {
  if (storageOut !== null) return
  // Taken before the first await: two reads start one ask.
  const mine = {}
  storageOut = mine

  try {
    if (!followsStorage((await lastServer($))?.storage ?? reported)) return
    const name = await serverStorage($)
    const held = await lastServer($)
    if (name === null || storageOut !== mine) return
    const told = withStorage(held, name) as PanelServer
    if (held?.storage === told.storage && held.isFallback === told.isFallback) return

    latestServer = told
    await update($, server, known => (storageOut === mine ? told : known))
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  } finally {
    // After a reset another may be out.
    if (storageOut === mine) storageOut = null
  }
}

// Callers do not await it, so it never rejects. `isEnding` is the run asked for at a session's end.
// It asks however recent the last answer is. That call is cut short after 1.5 s, so a failure says
// nothing about the engine: the earlier answer stays and the next prompt asks. `isTurnEnd` is a main
// loop's, where a read owed for moved memories is made, however recent the last answer is. A forced
// read is made by the next run to start, whoever asks for it.
async function refresh($: EngineInterface, isEnding = false, isTurnEnd = false) {
  // Taken before the first await: two prompts at once start one process.
  if (!isInteractive || isRefreshing) return
  isRefreshing = true
  // Spent only by a run that starts: one already in flight may have read before the move.
  const isAfterMove = isTurnEnd && isReadDue
  if (isAfterMove) isReadDue = false
  const isForced = isForcedDue
  isForcedDue = false

  try {
    // The project's root, which a shell `cd` does not move. Read before the run: an answer that lands
    // after a move is not about the new directory.
    const dir = await $.session.root()
    if (!isEnding && !isOwed && !isAfterMove && !isForced) {
      const last = await lastAnswer($, dir)
      const attempt = last && { at: last.at, isOk: last.state === 'ready' }
      if (!isDue(attempt, await $.clock.now())) return
    }

    // Off runs nothing: the person turned the panel off, not only its drawing. The choice is read
    // only once a run is due, and the run is owed until the panel is on again.
    isSkipped = (await chosen($)) === 'off'
    if (isSkipped) return

    const found = await askEngine($, dir)
    if (isEnding && found.state === 'failed') {
      isOwed = true

      return
    }

    const at = await $.clock.now()
    // A read with no status says nothing of sync.
    if (found.status !== null) stall = trackStall(stall, found.status.sync, at, ticks)

    awaitEngine($, found.state === 'missing')
    const answer = { ...found, dir, at }
    latest = answer
    isOwed = false
    await update($, engine, () => answer)
    if (found.status?.reembed === true) await dropScan($)
    if (!isEnding) void followStorage($, found.status?.storage ?? null)
  } catch (error) {
    if (isEnding) isOwed = true
    logError($, error)
  } finally {
    isRefreshing = false
    // Asked for while this run was out.
    if (isForcedDue) void refresh($)
  }
}

// Nothing else would ask again before the next prompt. One look is pending at a time; a drawing
// follows from the answer it stores.
function awaitEngine($: EngineInterface, isMissing: boolean) {
  if (!isMissing) {
    engineRetry?.cancel()
    engineRetry = null
    engineRetries = 0

    return
  }
  if (engineRetry || engineRetries >= ENGINE_RETRIES) return
  engineRetries += 1
  engineRetry = $.clock.after(ENGINE_RETRY_MS, () => {
    engineRetry = null
    forceRead($)
  })
}

// Reads the status now, or as soon as the run in flight has ended.
function forceRead($: EngineInterface) {
  isForcedDue = true
  void refresh($)
}

// The state copy is unset until a choice is made here, and again after /clear or /resume.
async function chosen($: EngineInterface): Promise<PanelChoice> {
  const drawn = await read($, choice)
  if (drawn !== null) return drawn

  const stored = await $.store.get('choice')

  return stored === 'line' || stored === 'off' ? stored : 'sidebar'
}

// Reads what was left out while the panel was off, once it is on.
function readSkipped($: EngineInterface) {
  if (!isSkipped) return
  isSkipped = false
  forceRead($)
}

async function choose($: EngineInterface, word: PanelChoice) {
  await $.store.set('choice', word)
  await update($, choice, () => word)
  if (word !== 'sidebar') markStretch()
  if (word === 'off') return stopMinute()
  startMinute($)
  readSkipped($)
  if (word === 'sidebar') void readAgents($, agentsShown($))
}

// The agents are read for a desktop's sidebar alone, on a build that draws the section, and only
// while it is on show: not behind the line bar, nor while its pane waits to be placed.
async function isAgentsShown($: EngineInterface) {
  return isInteractive && isDrawingBars && seen.desktop?.isFullscreen !== false &&
    (await chosen($)) === 'sidebar' && (await attached($)).includes('desktop') && (await isDocked($))
}

// Asked at each read, so that an `off` or a `line` picked elsewhere stops them.
function agentsShown($: EngineInterface) {
  return () => isAgentsShown($)
}

// Another plugin's `ui.close` hook may keep the pane: drawing again would only ask again, and again.
async function closePane($: EngineInterface) {
  if (!(await ourPane($))) return
  await $.ui.close({ id: PANE })
  if (!(await ourPane($))) $.ui.invalidate('ui.render')
}

// Closes a pane the choice no longer asks for. The drawing that called for it may be old by now, so
// the choice is read again, and a pending open is left to read it itself. Callers do not await it,
// so it never rejects.
async function closeUnwanted($: EngineInterface) {
  try {
    if ((await chosen($)) !== 'sidebar' && !isOpening) await closePane($)
  } catch (error) {
    logError($, error)
  }
}

// `line` and `off` take the sidebar away.
async function leaveSidebar($: EngineInterface, word: 'line' | 'off') {
  await choose($, word)
  await closePane($)
}

// A long turn or an idle stretch brings no prompt, so the timer asks by itself: once to confirm a
// stall, and for a sidebar that shows, whenever its status is old. Else it reads and redraws nothing.
async function tickMinute($: EngineInterface) {
  ticks += 1

  try {
    // Off may have been picked in another session.
    if ((await chosen($)) === 'off') return stopMinute()

    // One read for each count, whatever comes of it.
    if (stall && !stall.isStalled && !stall.isTried && ticks - stall.since >= stall.wait) {
      stall = { ...stall, isTried: true }
      forceRead($)
    }

    // A pane only waiting for width reads nothing.
    if ((await ourPane($))?.isPlaced !== true) return
    void tickAgents($, agentsShown($))
    $.ui.invalidate('ui.render')
    refreshLists($)
    void readPinned($)
    void readRecalled($)
    void refreshSyncTab($)
    const last = (await read($, engine)) ?? latest
    if (last && isStale(last.at, await $.clock.now())) void refresh($)
  } catch (error) {
    logError($, error)
  }
}

// At most one. It writes no state, so a drawing may start it.
function startMinute($: EngineInterface) {
  minute ??= $.clock.every(60000, () => void tickMinute($))
}

function stopMinute() {
  minute?.cancel()
  minute = null
}

// The desktop app drives Claude Code over the SDK, so its session does not say it is interactive: the
// app's surface in the roster says so. A terminal there says nothing more than the session does.
const isApp = (surface: string) => surface !== 'terminal'

async function keepUsage($: EngineInterface, reading: PanelUsage) {
  latestLimits = reading.rateLimits
  try {
    await update($, usage, () => reading)
  } catch (error) {
    logError($, error)
  }
}

// The first reading; `session.measure` tells of each change after it.
async function readUsage($: EngineInterface) {
  const turn = usageTurn
  try {
    const { context, rateLimits } = await $.session.usage()
    if (turn === usageTurn) await keepUsage($, { context, rateLimits })
  } catch (error) {
    logError($, error)
  }
}

// The fill that was measured is no longer the conversation's.
async function dropContext($: EngineInterface) {
  usageTurn += 1
  try {
    await update($, usage, known => known && { ...known, context: null })
  } catch (error) {
    logError($, error)
  }
}

// What waits on a person being there. Run at a start, and when an app attaches after one.
function wake($: EngineInterface) {
  // The band may have been drawn already, without the bar and without reading any state, so no
  // write would draw it again. After a reload nothing may be written at all.
  if (isInteractive) $.ui.invalidate('ui.render')
  void refresh($)
  refreshLists($)
  if (isInteractive) void startUnlessOff($)
  if (isInteractive) void readUsage($)
  void readAgents($, agentsShown($))
}

// Callers do not await it, so it never rejects.
async function startUnlessOff($: EngineInterface) {
  try {
    if ((await chosen($)) !== 'off') startMinute($)
  } catch (error) {
    logError($, error)
  }
}

// Read before an open, so that the first drawing of the first pane ever is the card. A card still
// waiting for its pane comes down here once another session has shown it.
async function readCard($: EngineInterface) {
  try {
    const isSeen = await $.store.get('cardSeen')
    // A card a drawing here has put up stays up, though the store by now says seen.
    if (!isCardSeen) isCardUp = !isSeen
  } catch (error) {
    logError($, error)
  }
}

async function markCardSeen($: EngineInterface) {
  try {
    await $.store.set('cardSeen', true)
  } catch (error) {
    logError($, error)
  }
}

function dismissCard($: EngineInterface) {
  isCardUp = false
  $.ui.invalidate('ui.render')
}

// A turn of its own once the session is idle, which the press does not wait for.
function submitCompact($: EngineInterface) {
  isReadDue = true
  void $.prompt
    .submit({ text: COMPACT_PROMPT })
    // Resolves as its turn starts: a turn that was under way has ended, and may have spent the read.
    .then(() => {
      isReadDue = true
    })
    .catch(error => logError($, error))
}

// A turn of its own, as Compact's, after which the status is read.
function submitReview($: EngineInterface) {
  isReviewDue = true
  void $.prompt
    .submit({ text: reviewPrompt($.plugin.root) })
    // As Compact's: the turn that was under way has ended, and may have spent the read.
    .then(() => {
      isReviewDue = true
    })
    .catch(error => logError($, error))
}

// One `sync now`, ended by the engine or cut off after ten minutes. It outlives the press, so a timer
// starts it; nothing awaits it, so it never rejects. Its output only picks the toast's words.
async function submitSync($: EngineInterface) {
  // Taken before the first await: two presses start one run.
  if (isSyncing || isSettingUp) return
  isSyncing = true
  dropLeaveConfirm()

  const run = await startSyncRun($)
  let result = null
  try {
    try {
      $.ui.toast('total-recall: syncing…')
      $.ui.invalidate('ui.render')
      const found = await findEngine($)
      if (found.state === 'ready') {
        result = await $.process.run([found.path, 'sync', 'now'], { timeoutMs: 600000 })
      }
    } catch (error) {
      logError($, error)
    }
    // While still syncing: a run started after this takes the ending away, never the reverse.
    await setSyncEnding($, run, syncEndText(result))
  } finally {
    isSyncing = false
  }

  try {
    $.ui.toast(syncEndText(result))
    oweReviewRead()
    void refreshSyncTab($)
    forceRead($)
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

// One join, start or leave, ended as `submitSync`'s run is. Neither the address nor what the engine
// said of it is logged. It never rejects.
async function submitSetup($: EngineInterface, kind: SetupKind, address = '') {
  const argv: string[] | null = kind === 'leave' ? ['sync', 'leave'] : setupArgv(kind, address)
  // Taken before the first await: one setup run or sync at a time.
  if (argv === null || isSyncing || isSettingUp) return
  isSettingUp = true

  let ending: { ok: boolean; lines: string[] }
  let isWanted = false
  try {
    const run = await startSetup($, kind)
    let result = null
    try {
      $.ui.invalidate('ui.render')
      const found = await findEngine($)
      if (found.state === 'ready') {
        result = await $.process.run([found.path, ...argv], { timeoutMs: 600000 })
      }
    } catch (error) {
      logError($, error)
    }
    ending = setupEnding(kind, result)
    isWanted = await endSetup($, run, ending)
  } finally {
    isSettingUp = false
  }

  try {
    // The server follows the configuration some seconds after it is written. A run that did not work
    // may have written it too.
    $.clock.after(FOLLOW_MS, () => {
      forceRead($)
      void refreshSyncTab($)
    })
    // The guard is free by now, so the sync that follows a join takes it.
    if (isWanted && ending.ok && kind !== 'leave') void submitSync($)
    oweReviewRead()
    void refreshSyncTab($)
    forceRead($)
    $.ui.invalidate('ui.render')
  } catch (error) {
    logError($, error)
  }
}

// A press of Leave or of its confirm. It never rejects.
async function pressSyncLeave($: EngineInterface, isSecond: boolean) {
  if (await pressLeave($, isSecond)) await submitSetup($, 'leave')
}

// The width an open is latched by: a desktop app may give none.
const widthOf = (surface: Docking) => seen[surface]?.columns ?? 0

// Opens the pane, on the person's behalf where the caller is their command or press. A failure is
// not tried again at this width.
async function openPane($: EngineInterface, surface: Docking) {
  const columns = widthOf(surface)
  await readCard($)
  try {
    await $.ui.open({ id: PANE, title: PANE, columns: PANE_COLUMNS })
  } catch (error) {
    failedAt[surface] = columns
    $.ui.invalidate('ui.render')
    throw error
  }

  // Another plugin's `ui.open` hook may answer in the engine's place, saying placed or not: with no
  // pane listed, every drawing would ask again.
  if (!(await ourPane($))) failedAt[surface] = columns

  // A Hide or a command may have landed while the open was pending.
  if ((await chosen($)) !== 'sidebar') await closePane($)
  $.ui.invalidate('ui.render')
  refreshLists($)
  owePins()
  void readPinned($)
  oweReviewRead()
  void refreshSyncTab($)
  void readAgents($, agentsShown($))
}

// Opens the pane unasked where the last drawing left room for it. Callers do not await it, so it
// never rejects.
async function autoOpen($: EngineInterface, surface: Docking) {
  // Taken before the first await: two drawings open one pane.
  if (!isInteractive || isOpening) return
  isOpening = true

  try {
    if (!paneWanted(await chosen($), seen[surface]) || failedAt[surface] === widthOf(surface)) return
    // A listed pane that is not placed waits for width, and the engine places it by itself.
    if (await ourPane($)) return
    await openPane($, surface)
  } catch (error) {
    logError($, error)
  } finally {
    isOpening = false
  }
}

// What the session draws on. Where that cannot be asked, it is taken for a terminal alone.
async function attached($: EngineInterface): Promise<readonly string[]> {
  try {
    return await $.session.surfaces()
  } catch (error) {
    logError($, error)

    return []
  }
}

// Where an asked-for sidebar would dock: the desktop app where it is attached and can, else the
// terminal.
function dockFor(surfaces: readonly string[]): Docking {
  const isDesktop = surfaces.includes('desktop') && seen.desktop?.isFullscreen !== false

  return isDesktop || (surfaces.includes('desktop') && !surfaces.includes('terminal')) ? 'desktop' : 'terminal'
}

// The person asked for the sidebar: their open is placed at any width, and places a waiting pane.
// False where it cannot dock and is not docked. `hasWidth` is that the person's own command has just
// told the terminal's width, which is then believed over the pane's listing.
async function askedOpen($: EngineInterface, hasWidth = false) {
  // So that the drawing which saving the choice brings does not open one of its own.
  isOpening = true

  try {
    await choose($, 'sidebar')
    const surface = dockFor(await attached($))
    failedAt[surface] = null
    // The desktop app places an asked-for pane at any width; only its own word refuses it.
    if (surface === 'desktop') {
      if (seen.desktop?.isFullscreen === false) return isDocked($)
    } else if (!canDock(seen.terminal)) {
      // With no width just told, a docked one needs no room found for it: after a reload none is
      // known. A pane hidden behind a tab stays listed as placed when the terminal narrows.
      return !hasWidth && (await isDocked($))
    }
    await openPane($, surface)

    return true
  } finally {
    isOpening = false
  }
}

async function refusal($: EngineInterface) {
  return dockFor(await attached($)) === 'desktop' ? NO_DOCK_DESKTOP : NO_DOCK
}

async function pressSidebar($: EngineInterface) {
  try {
    if (!(await askedOpen($))) $.ui.toast(await refusal($))
  } catch (error) {
    logError($, error)
  }
}

async function answerCommand($: EngineInterface, args: string, hasWidth: boolean) {
  const word = parseChoice(args) as PanelChoice | 'status' | null
  if (word === null) return USAGE

  if (word === 'sidebar') return (await askedOpen($, hasWidth)) ? SHOWN.sidebar : refusal($)

  if (word !== 'status') {
    await leaveSidebar($, word)

    return SHOWN[word]
  }

  try {
    const answer = await runStatus($, await $.session.root(), [])
    if (answer.state === 'missing') return ENGINE_WAIT_LONG

    return answer.stdout.trim() || 'status unavailable'
  } catch (error) {
    logError($, error)

    return 'status unavailable'
  }
}

export const register: Register = (on, options) => {
  isEnabled.issue = isIssuesOn(options)
  isEnabled.pull = isPullsOn(options)

  on('session.start', async ($, e, next) => {
    storageOut = null
    await dropWarnings($)
    await resetNow($)
    await resetSyncTab($)
    await resetArchive($)
    await recoverArchive($)
    await resetReview($)
    await resetRunning($)
    // Kept, not assigned: an app may have attached while this waited.
    const surfaces = await attached($)
    isInteractive ||= e.isInteractive || surfaces.some(isApp)

    try {
      const { version } = await $.session.version()
      isScrolling = canScroll(version)
      isDrawingBars = canDrawBars(version)
    } catch (error) {
      logError($, error)
    }

    try {
      await $.command.register({
        name: 'total-recall-panel',
        description: 'Show the total-recall sidebar or line bar, hide both, or print the status',
        argumentHint: 'sidebar | line | off | status',
      })
    } catch (error) {
      logError($, error)
    }

    pluginVersion = null
    try {
      pluginVersion = versionFrom(await $.fs.read(`${$.plugin.root}/.claude-plugin/plugin.json`))
    } catch (error) {
      logError($, error)
    }

    wake($)

    return next(e)
  })

  on('session.measure', async ($, e, next) => {
    usageTurn += 1
    await keepUsage($, { context: e.context, rateLimits: e.rateLimits })

    return next(e)
  })

  // Nothing is measured until the next response. A precompute changes nothing, nor does a veto, and a
  // subagent's compaction is its own.
  on('session.compact', async ($, e, next) => {
    const result = await next(e)
    if (e.agentId === undefined && e.trigger !== 'precompute' && result.skip === undefined) await dropContext($)

    return result
  })

  // At a launch the desktop app attaches just after the start.
  on('session.attach', async ($, e, next) => {
    if (!isInteractive && isApp(e.surface)) {
      isInteractive = true
      wake($)
    }
    const attach = await next(e)
    // Every desktop attach, once the roster holds it.
    if (e.surface === 'desktop') void readAgents($, agentsShown($))

    return attach
  })

  on('session.detach', async ($, e, next) => {
    const left = await next(e)
    // Without a desktop nothing is read, so the next read hides what ended meanwhile. Another
    // desktop may still be attached.
    if (e.surface === 'desktop' && !(await attached($)).includes('desktop')) markStretch()

    return left
  })

  // A spawn also wakes a finished agent; the list holds it once the spawn has gone through.
  on('agent.spawn', async ($, e, next) => {
    const spawned = await next(e)
    void readAgents($, agentsShown($))

    return spawned
  })

  // A woken or resumed agent reads as busy from here.
  on('turn.start', ($, e, next) => {
    void readAgents($, agentsShown($))

    return next(e)
  })

  // The only events that carry the background tasks.
  on('classic.Stop', ($, e, next) => {
    if (isInteractive && isDrawingBars) void keepBackground($, e.background_tasks)

    return next(e)
  })
  on('classic.SubagentStop', ($, e, next) => {
    if (isInteractive && isDrawingBars) void keepBackground($, e.background_tasks)

    return next(e)
  })

  on('prompt.submit', ($, e, next) => {
    // Only the person's own prompt hides the ended agents.
    if (isPersonPrompt(e.origin?.kind)) void hideAtPrompt($, agentsShown($))
    else void readAgents($, agentsShown($))
    void refresh($)
    refreshLists($)
    // Another session's `off`, taken back, leaves a docked sidebar with no drawing of the band to
    // start the timer again.
    if (isInteractive && minute === null) void startUnlessOff($)

    return next(e)
  })

  on('turn.complete', ($, e, next) => {
    const isMain = e.agentId === undefined
    if (isMain && isReviewDue) {
      isReviewDue = false
      isForcedDue = true
    }
    void refresh($, false, isMain)
    if (e.agentId === undefined) void readAgents($, agentsShown($))
    else void noteTurnEnd($, e.agentId, e.reason, agentsShown($))
    refreshLists($)
    if (isMain) {
      void readPinned($)
      void readRecalled($)
      void refreshSyncTab($)
    }

    return next(e)
  })

  // Neither is followed by a `session.start`, so the status is asked for here.
  on('session.end', async ($, e, next) => {
    if (e.reason === 'clear' || e.reason === 'resume') {
      usageTurn += 1
      storageOut = null
      // A card that was drawn goes with its session; one still waiting for its pane stays due.
      if (isCardSeen) dismissCard($)

      try {
        await update($, counts, () => ({ searches: 0, used: 0, stored: 0 }))
        await update($, tasks, () => [])
        // The ending conversation's fill; its figures are still what `usage()` would give here.
        await update($, usage, () => null)
      } catch (error) {
        logError($, error)
      }
      await resetNow($)
      await resetSyncTab($)
      await resetArchive($)
      await resetReview($)
      await resetRunning($)

      void refresh($, true)
      // Not now: the engine may still answer for the session that is ending.
      $.clock.after(NEXT_SESSION_MS, () => void readAgents($, agentsShown($)))
      // Nor now: the state is emptied once this has run.
      $.clock.after(NEXT_SESSION_MS, () => void keepArchiveMarker($))
    }

    return next(e)
  })

  // Subagents' calls come here too. `update` rereads on a miss, so parallel calls lose none.
  on('tool.call', async ($, e, next) => {
    const ran = await next(e)
    const tool = String(e.tool)

    // The tool's arguments are spread on the event, so it is the call's input too.
    try {
      const isSubagent = e.agentId !== undefined
      if (counterOf(tool, e) !== null) {
        await update($, counts, known => countAfter(known, tool, e, ran))
      }
      if (isTaskTool(tool)) {
        await update($, tasks, known => tasksAfter(known, { tool, input: e, ran, isSubagent }))
      }
      // Only noted: a compaction runs in a background agent, which ends after the turn that began it.
      if (movesMemories(tool, ran)) isReadDue = true
      if (changesPins(tool, e, ran)) owePins()
      const told = sessionServer(tool, ran, isSubagent) as PanelServer | null
      if (told !== null) {
        storageOut = null
        latestServer = told
        await update($, server, () => told)
      }
      await recordNow($, tool, e, ran)
    } catch (error) {
      logError($, error)
    }

    return ran
  })

  on('command.run', { command: 'total-recall-panel' }, async ($, e) => {
    // With nobody at the prompt nothing is read, stored or said, typed command or not.
    if (!isInteractive) return { isTextDisplayOnly: true }

    // The terminal's own width, pane or no pane. A command names no surface, so only the person's
    // Enter at the terminal tells of it, not one from a phone or an SDK host, and not where no
    // terminal is attached.
    const surfaces = await attached($)
    const hasWidth = e.origin?.kind === 'composer' && e.presentation !== undefined &&
      (surfaces.length === 0 || surfaces.includes('terminal'))
    if (hasWidth) {
      seen.terminal = { isFullscreen: e.presentation.isFullscreen, columns: e.presentation.columns }
    }

    let text

    try {
      text = await answerCommand($, e.args, hasWidth)
    } catch (error) {
      logError($, error)
      text = 'The panel command failed.'
    }

    return { text, isTextDisplayOnly: true }
  })

  on('ui.render', { component: 'AbovePrompt' }, async ($, e, next) => {
    const beneath = await next(e)
    if (!isInteractive || e.props.hasSurvey) return beneath

    try {
      const view = await chosen($)
      // The terminal and the desktop app dock the sidebar. Another surface, say a phone beside a
      // docked terminal, is drawn the bar and decides nothing.
      const isTerminal = e.surface === 'terminal'
      const surface: Docking | null = e.surface === 'terminal' || e.surface === 'desktop' ? e.surface : null
      if (surface === 'desktop') {
        seen.desktop = {
          surface: 'desktop',
          isFullscreen: e.viewport?.isFullscreen,
          columns: e.viewport?.columns,
        }
      }
      let isShowing = surface !== null && (await isDocked($))
      if (surface === 'desktop' && seen.desktop?.isFullscreen === false) isShowing = false
      // The sidebar may have come to be shown with no event of its own.
      if (surface === 'desktop' && isShowing && isDrawingBars) {
        $.clock.after(0, () => void readIfUnread($, agentsShown($)))
      }
      if (isTerminal && isShowing && (await attached($)).includes('desktop')) {
        isShowing = isDockedAtTerminal && e.viewport?.isFullscreen !== false
      }
      // An `off` of another session's may have stopped the timer, and since been taken back.
      if (view !== 'off') {
        startMinute($)
        // Another session may have turned it on. Outside the drawing, which may write nothing.
        if (isSkipped) $.clock.after(0, () => readSkipped($))
      }
      if (surface !== null) {
        // With the pane beside it a drawing may report the transcript's width, so none is taken then.
        if (isTerminal && !isShowing && e.viewport) {
          seen.terminal = { isFullscreen: e.viewport.isFullscreen === true, columns: e.viewport.columns }
        }
        // Both run outside the drawing, which may write nothing and does not wait for them.
        if (!isShowing && paneWanted(view, seen[surface])) $.clock.after(0, () => void autoOpen($, surface))
        // A `line` or `off` picked in another session, read here once the state holds no pick.
        if (view !== 'sidebar' && (await ourPane($))) $.clock.after(0, () => void closeUnwanted($))
      }
      if (!isBarShown(view, isShowing)) return beneath

      const known = await lastAnswer($, await $.session.root())
      const line = barText({
        engine: known?.state ?? 'pending',
        status: known?.status ?? null,
        server: await lastServer($),
        counts: await read($, counts),
        tasks: await read($, tasks),
        now: await $.clock.now(),
        isStalled: stall?.isStalled === true,
      })
      const { Box, Button, Text } = $.ui.resolve(e)

      return (
        <Box flexDirection="column">
          {beneath}
          <Box flexDirection="row" columnGap={2}>
            <Box flexShrink={1}>
              <Text wrap="truncate-end">{line}</Text>
            </Box>
            <Box flexDirection="row" columnGap={2} flexShrink={0}>
              {surface !== null && hasSidebarButton(view, seen[surface]) && (
                <Button key="sidebar" label="Sidebar" onPress={() => pressSidebar($)} />
              )}
              <Button
                key="hide"
                label="Hide"
                onPress={() => leaveSidebar($, 'off').catch(error => logError($, error))}
              />
            </Box>
          </Box>
        </Box>
      )
    } catch (error) {
      logError($, error)

      return beneath
    }
  })

  on('ui.render', { component: 'Pane', requestId: PANE }, async ($, e, next) => {
    if (!isInteractive) return next(e)

    try {
      const { Box, Button, Link, Progress, Text } = $.ui.resolve(e)
      const isTerminal = e.surface === 'terminal'
      const isDesktop = e.surface === 'desktop'
      if (isTerminal) {
        // Told to the bar outside the drawing, and only when it changes, or each drawing would ask
        // for another.
        const isHere = e.props.placement !== 'inline'
        if (isHere !== isDockedAtTerminal) {
          isDockedAtTerminal = isHere
          $.clock.after(0, () => $.ui.invalidate('ui.render'))
        }
      }
      // Above the terminal's prompt the bar belongs, not the sidebar: the pane is closed, the choice
      // kept, unless the desktop app is showing it. Another surface may seat it where it likes.
      if (isTerminal && e.props.placement === 'inline') {
        const isInDesktop = seen.desktop?.isFullscreen !== false && (await attached($)).includes('desktop')
        if (isInDesktop) return <Text>{IN_DESKTOP}</Text>
        $.clock.after(0, () => void closePane($).catch(error => logError($, error)))

        return <Box />
      }
      // A minimized pane takes a glance, and clicks may not reach it: the bar's line, no buttons.
      // Before the card, which it must not count as seen.
      if (e.props.placement === 'widget') {
        const last = await lastAnswer($, await $.session.root())
        const line = barText({
          engine: last?.state ?? 'pending',
          status: last?.status ?? null,
          server: await lastServer($),
          counts: await read($, counts),
          tasks: await read($, tasks),
          now: await $.clock.now(),
          isStalled: stall?.isStalled === true,
        })

        return <Text>{line}</Text>
      }
      const known = await lastAnswer($, await $.session.root())
      const told = await lastServer($)
      const toLine = () => leaveSidebar($, 'line').catch(error => logError($, error))

      // The card is for a surface that docks the sidebar.
      if ((isTerminal || isDesktop) && isCardUp) {
        if (!isCardSeen) {
          isCardSeen = true
          // Outside the drawing, which may write nothing.
          $.clock.after(0, () => void markCardSeen($))
        }

        return drawCard(
          { Box, Button, Text },
          cardText(told?.storage ?? known?.status?.storage ?? null),
          {
            gotIt: () => dismissCard($),
            bar: () => {
              dismissCard($)

              return toLine()
            },
          },
        )
      }

      const dir = await $.session.root()
      const shownIssues = await lastList($, dir, 'issue')
      const shownPulls = await lastList($, dir, 'pull')
      const model = sidebarModel({
        engine: known?.state ?? 'pending',
        status: known?.status ?? null,
        server: told,
        at: known?.at,
        now: await $.clock.now(),
        counts: await read($, counts),
        tasks: await read($, tasks),
        issues: shownIssues?.issues ?? null,
        issuesMore: shownIssues?.more ?? null,
        pulls: shownPulls?.issues ?? null,
        pullsMore: shownPulls?.more ?? null,
        isStalled: stall?.isStalled === true,
        isSyncing,
        isSettingUp,
        running: isDesktop && isDrawingBars ? await runningModel($) : null,
      })

      // The terminal and the desktop app have the other views; the thin lines are the desktop's alone.
      const isLined = isDesktop && isDrawingBars
      let views: SidebarViews | null = null
      if (isTerminal || isDesktop) {
        // A pane placed late is first known of here.
        if (isDesktop && isDrawingBars) $.clock.after(0, () => void readIfUnread($, agentsShown($)))
        // A call may outlive the press, so a timer starts it.
        const toView = (view: PanelNow['view']) => () => {
          $.clock.after(0, () => void pressView($, view))
        }
        const pressRows: NowPress = {
          row: (list, id) => {
            $.clock.after(0, () => void pressRow($, list, id))
          },
          act: (name, id) => {
            $.clock.after(0, () => void pressAction($, name, id))
          },
        }
        // Search is the desktop's alone: its field does not work right in a terminal. The two share the
        // view on show, so a terminal whose desktop is on Search draws the Overview. Sync is in both.
        const hasSearch = isDesktop && isDrawingBars
        const hasSync = isDrawingBars
        const chosen = await viewOf($)
        const view = chosen === 'search' && !hasSearch ? 'overview' : chosen
        const store = {
          storage: told?.storage ?? known?.status?.storage ?? null,
          hasStatus: known?.state === 'ready' && known.status !== null,
          // A terminal's columns are exact; the desktop's font fits more.
          isTerminal,
          columns: e.props.bodyColumns,
          sync: known?.status?.sync ?? null,
        }
        const width = e.props.bodyColumns
        const kept = (await read($, usage)) ?? { context: null, rateLimits: latestLimits }
        views = {
          bars: isDrawingBars ? usageBars(kept, await $.clock.now()) : [],
          current: view,
          width,
          isLined,
          hasSearch,
          hasSync,
          isPlain: isDesktop,
          press: {
            overview: toView('overview'), now: toView('now'), search: toView('search'),
            stats: toView('stats'), sync: toView('sync'),
          },
          body: null,
        }
        // As the tabs: the styles go with the builds that take a box that scrolls.
        const style = { isScrolling, isStyled: isScrolling, isLined, width }
        if (view === 'now') {
          views.body = drawNow({ Box, Button, Text }, await nowDrawing($, width, store), pressRows, style)
        } else if (view === 'search') {
          // Taken here: only the desktop has the view, and so the field and the choice.
          const { Input, Select } = $.ui.resolve(e) as Elements['desktop']
          views.body = drawSearch(
            { Box, Button, Input, Select, Text },
            await searchDrawing($, width, store),
            {
              ...pressRows,
              search: query => { $.clock.after(0, () => void pressSearch($, query)) },
              kind: kind => { $.clock.after(0, () => void pressKind($, kind)) },
            },
            style,
          )
        } else if (view === 'stats') {
          const { reembed = null } = known?.status ?? {}
          views.body = drawStats(
            { Box, Button, Text },
            await statsDrawing($, width, { ...store, reembed }),
            { ...pressRows, scan: () => { $.clock.after(0, () => void pressScan($)) } },
            style,
          )
        } else if (view === 'sync') {
          const review = drawReview(
            { Box, Button, Text },
            await reviewDrawing($, await isJoinedRead($), isSyncing),
            {
              row: key => { $.clock.after(0, () => void pressReviewRow($, key)) },
              page: (section, step) => { $.clock.after(0, () => void pressPage($, section, step)) },
              answer: (key, action) => { $.clock.after(0, () => void pressReviewAnswer($, key, action)) },
            },
            { ...style, labelWidth: labelWidthOf(width, isTerminal) },
          )
          // The address field is the desktop's alone, as Search's is.
          const Input = isDesktop ? ($.ui.resolve(e) as Elements['desktop']).Input : undefined
          views.body = drawSync(
            { Box, Button, Input, Text },
            await syncDrawing($, { isSyncing, isSettingUp, isDesktop, archiveRun: await archiveRunState($) }),
            {
              sync: () => { $.clock.after(0, () => void submitSync($)) },
              type: noteAddress,
              setup: (kind, drawn) => {
                $.clock.after(0, () => void submitSetup($, kind, addressOf(drawn)))
              },
              leave: isSecond => { $.clock.after(0, () => void pressSyncLeave($, isSecond)) },
              backfill: () => { $.clock.after(0, () => void runArchiveJob($, 'backfill')) },
              embed: () => { $.clock.after(0, () => void runArchiveJob($, 'embed')) },
              off: () => { $.clock.after(0, () => void pressArchiveOff($)) },
            },
            style,
            review,
          )
        }
      }

      // Whether `Review` has a tab to lead to: drawn, and not found to be without `panel sync`.
      const hasReviewTab = views?.hasSync === true && !(await isSyncUnavailable($))

      return drawSidebar({ Box, Button, Link, Progress, Text }, model, {
        bar: toLine,
        hide: () => leaveSidebar($, 'off').catch(error => logError($, error)),
        compact: () => submitCompact($),
        clear: () => update($, tasks, () => []).catch(error => logError($, error)),
        sync: () => $.clock.after(0, () => void submitSync($)),
        // The Sync tab where it is drawn and the engine has the list; else the assistant is asked.
        review: () => {
          if (!hasReviewTab || isReviewUnavailable()) return submitReview($)
          $.clock.after(0, () => void pressView($, 'sync'))
        },
      }, isScrolling, views, {
        version: pluginVersion, rows: e.props.scroll.bodyRows, columns: e.props.bodyColumns,
      })
    } catch (error) {
      logError($, error)

      return next(e)
    }
  })

  // The close mark means "the line bar instead". The mod's own close changes no choice.
  on('ui.close', { id: PANE }, async ($, e, next) => {
    const closed = await next(e)
    if (!isInteractive) return closed
    // A pane opened again later has not been drawn by the terminal yet.
    isDockedAtTerminal = false
    dropConfirm()
    dropReviewConfirm()
    dropLeaveConfirm()
    await dropArchiveConfirm($)

    try {
      const word = choiceOnClose(e.origin.kind) as 'line' | null
      if (word !== null) await choose($, word)
    } catch (error) {
      logError($, error)
    }

    $.ui.invalidate('ui.render')

    return closed
  })
}
