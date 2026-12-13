// hooks/panel/register.tsx — the panel mod: a docked sidebar where the terminal has room, one line
// above the prompt where it has not, and /total-recall-panel.
//
// Not loaded for users yet: hooks/hooks.json does not name it, and scripts/panel-mod-copy.js makes
// a copy that does. Only this file touches the mod API; the rules are in logic.js.
//
// Nothing here blocks or rewrites anything, adds to the model's context, or waits on the engine
// before letting a prompt through. A failure logs its name to the debug log and nothing else.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

// @ts-ignore: plain JavaScript without declarations, tested by logic.test.js
import { barText, canDock, choiceOnClose, countAfter, counterOf, hasSidebarButton, isBarShown, isDue, paneWanted, parseChoice, parseStatus, sidebarModel } from './logic.js'
import type { PanelChoice, PanelEngine } from '../../types'

const counts = atom({ plugin: 'total-recall', key: 'counts' } as const, { searches: 0, used: 0, stored: 0 })
const engine = atom({ plugin: 'total-recall', key: 'engine' } as const, null)
// The choice lives in `$.store`; this copy redraws the bar when it changes.
const choice = atom({ plugin: 'total-recall', key: 'choice' } as const, null)

const USAGE = 'Usage: /total-recall-panel sidebar | line | off | status'
const SHOWN = {
  sidebar: 'Showing the sidebar.',
  line: 'Showing the line bar.',
  off: 'The panel is off.',
}
const NO_DOCK = 'The sidebar needs the fullscreen layout and at least 110 columns.'
// The sidebar's pane, and the columns it asks for.
const PANE = 'total-recall'
const PANE_COLUMNS = 34

// All are lost on a reload, which raises `session.start` again.
let isInteractive = false
let isRefreshing = false
// The run at a session's end came to nothing: ask again, however recent the last answer is.
let isOwed = false
// The last answer, kept here as well: /clear and /resume empty `$.state` once `session.end` has
// run, which may be before or after the answer asked for there arrives.
let latest: PanelEngine | null = null
// A drawing may write no state, so what one learns is kept here; a reload draws again. `seen` is
// the layout and width of the terminal, `failedAt` the width an open came to nothing at.
let seen: { isFullscreen: boolean; columns: number } | null = null
let failedAt: number | null = null
let isOpening = false

function logError($: EngineInterface, error: unknown) {
  $.ui.log(`total-recall panel: ${(error as Error)?.name ?? 'Error'}`, { to: 'debug' })
}

// Runs this plugin's provisioned engine, found by hooks/engine-path.js, and no other, about the
// project of `dir`. Both runs are by argument vector, so a path with spaces stays whole. Rejects
// when either cannot run or finish.
async function runStatus($: EngineInterface, dir: string, flags: readonly string[]) {
  // From the plugin's directory: a bare `node` must not be found in the project's.
  const found = await $.process.run(['node', `${$.plugin.root}/hooks/engine-path.js`], {
    cwd: $.plugin.root,
  })
  if (found.exitCode !== 0) return { state: 'failed' as const, stdout: '' }

  const path = found.stdout.trim()
  if (path === '') return { state: 'missing' as const, stdout: '' }

  // Not from the plugin's directory: the engine resolves a relative TOTAL_RECALL_HOME against it.
  const ran = await $.process.run([path, 'panel', 'status', ...flags, '--project-dir', dir], {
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

// Callers do not await it, so it never rejects. `isEnding` is the run asked for at a session's end.
// It asks however recent the last answer is. That call is cut short after 1.5 s, so a failure says
// nothing about the engine: the earlier answer stays and the next prompt asks.
async function refresh($: EngineInterface, isEnding = false) {
  // Taken before the first await: two prompts at once start one process.
  if (!isInteractive || isRefreshing) return
  isRefreshing = true

  try {
    // The project's root, which a shell `cd` does not move. Read before the run: an answer that lands
    // after a move is not about the new directory.
    const dir = await $.session.root()
    if (!isEnding && !isOwed) {
      const last = await lastAnswer($, dir)
      const attempt = last && { at: last.at, isOk: last.state === 'ready' }
      if (!isDue(attempt, await $.clock.now())) return
    }

    const found = await askEngine($, dir)
    if (isEnding && found.state === 'failed') {
      isOwed = true

      return
    }

    const answer = { ...found, dir, at: await $.clock.now() }
    latest = answer
    isOwed = false
    await update($, engine, () => answer)
  } catch (error) {
    if (isEnding) isOwed = true
    logError($, error)
  } finally {
    isRefreshing = false
  }
}

// The state copy is unset until a choice is made here, and again after /clear or /resume.
async function chosen($: EngineInterface): Promise<PanelChoice> {
  const drawn = await read($, choice)
  if (drawn !== null) return drawn

  const stored = await $.store.get('choice')

  return stored === 'line' || stored === 'off' ? stored : 'sidebar'
}

async function choose($: EngineInterface, word: PanelChoice) {
  await $.store.set('choice', word)
  await update($, choice, () => word)
}

async function ourPane($: EngineInterface) {
  return (await $.ui.panes()).find(pane => pane.id === PANE)
}

// The engine's own record, so it holds after /clear and a reload. A sidebar behind another pane's
// tab is placed, so it counts.
async function isDocked($: EngineInterface) {
  return (await ourPane($))?.isPlaced === true
}

async function closePane($: EngineInterface) {
  if (!(await ourPane($))) return
  await $.ui.close({ id: PANE })
  $.ui.invalidate('ui.render')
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

// Opens the pane, on the person's behalf where the caller is their command or press. A failure is
// not tried again at this width.
async function openPane($: EngineInterface) {
  const columns = seen?.columns ?? null
  let opened
  try {
    opened = await $.ui.open({ id: PANE, title: PANE, columns: PANE_COLUMNS })
  } catch (error) {
    failedAt = columns
    $.ui.invalidate('ui.render')
    throw error
  }

  // Another plugin's `ui.open` hook may answer in the engine's place: with no pane listed, every
  // drawing would ask again.
  if (!opened.isPlaced && !(await ourPane($))) failedAt = columns

  // A Hide or a command may have landed while the open was pending.
  if ((await chosen($)) !== 'sidebar') await closePane($)
  $.ui.invalidate('ui.render')
}

// Opens the pane unasked where the last drawing left room for it. Callers do not await it, so it
// never rejects.
async function autoOpen($: EngineInterface) {
  // Taken before the first await: two drawings open one pane.
  if (!isInteractive || isOpening) return
  isOpening = true

  try {
    if (!paneWanted(await chosen($), seen) || failedAt === seen?.columns) return
    // A listed pane that is not placed waits for width, and the engine places it by itself.
    if (await ourPane($)) return
    await openPane($)
  } catch (error) {
    logError($, error)
  } finally {
    isOpening = false
  }
}

// The person asked for the sidebar: their open is placed at any width, and places a waiting pane.
// False where it cannot dock.
async function askedOpen($: EngineInterface) {
  // So that the drawing which saving the choice brings does not open one of its own.
  isOpening = true

  try {
    await choose($, 'sidebar')
    failedAt = null
    if (!canDock(seen)) return false
    await openPane($)

    return true
  } finally {
    isOpening = false
  }
}

async function pressSidebar($: EngineInterface) {
  try {
    if (!(await askedOpen($))) $.ui.toast(NO_DOCK)
  } catch (error) {
    logError($, error)
  }
}

async function answerCommand($: EngineInterface, args: string) {
  const word = parseChoice(args) as PanelChoice | 'status' | null
  if (word === null) return USAGE

  if (word === 'sidebar') return (await askedOpen($)) ? SHOWN.sidebar : NO_DOCK

  if (word !== 'status') {
    await leaveSidebar($, word)

    return SHOWN[word]
  }

  try {
    const answer = await runStatus($, await $.session.root(), [])
    if (answer.state === 'missing') return 'engine not installed yet'

    return answer.stdout.trim() || 'status unavailable'
  } catch (error) {
    logError($, error)

    return 'status unavailable'
  }
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    isInteractive = e.isInteractive

    try {
      await $.command.register({
        name: 'total-recall-panel',
        description: 'Show the total-recall sidebar or line bar, hide both, or print the status',
        argumentHint: 'sidebar | line | off | status',
      })
    } catch (error) {
      logError($, error)
    }

    // The band may have been drawn already, without the bar and without reading any state, so no
    // write would draw it again. After a reload nothing may be written at all.
    if (isInteractive) $.ui.invalidate('ui.render')
    void refresh($)

    return next(e)
  })

  on('prompt.submit', ($, e, next) => {
    void refresh($)

    return next(e)
  })

  on('turn.complete', ($, e, next) => {
    void refresh($)

    return next(e)
  })

  // Neither is followed by a `session.start`, so the status is asked for here.
  on('session.end', async ($, e, next) => {
    if (e.reason === 'clear' || e.reason === 'resume') {
      try {
        await update($, counts, () => ({ searches: 0, used: 0, stored: 0 }))
      } catch (error) {
        logError($, error)
      }

      void refresh($, true)
    }

    return next(e)
  })

  // Subagents' calls come here too. `update` rereads on a miss, so parallel calls lose none.
  on('tool.call', async ($, e, next) => {
    const ran = await next(e)
    const tool = String(e.tool)

    // The tool's arguments are spread on the event, so it is the call's input too.
    if (counterOf(tool, e) !== null) {
      try {
        await update($, counts, known => countAfter(known, tool, e, ran))
      } catch (error) {
        logError($, error)
      }
    }

    return ran
  })

  on('command.run', { command: 'total-recall-panel' }, async ($, e) => {
    // With nobody at the prompt nothing is read, stored or said, typed command or not.
    if (!isInteractive) return { isTextDisplayOnly: true }

    // The terminal's own width, pane or no pane. A command names no surface, so only the person's
    // Enter at the terminal tells of it, not one from a phone or an SDK host.
    if (e.origin?.kind === 'composer' && e.presentation) {
      seen = { isFullscreen: e.presentation.isFullscreen, columns: e.presentation.columns }
    }

    let text

    try {
      text = await answerCommand($, e.args)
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
      // The sidebar and its rules are the terminal's. Another surface, say a phone beside a docked
      // terminal, is drawn the bar and decides nothing.
      const isTerminal = e.surface === 'terminal'
      const isShowing = isTerminal && (await isDocked($))
      if (isTerminal) {
        // With the pane beside it a drawing may report the transcript's width, so none is taken then.
        if (!isShowing && e.viewport) {
          seen = { isFullscreen: e.viewport.isFullscreen === true, columns: e.viewport.columns }
        }
        // Both run outside the drawing, which may write nothing and does not wait for them.
        if (!isShowing && paneWanted(view, seen)) $.clock.after(0, () => void autoOpen($))
        // A `line` or `off` picked in another session, read here once the state holds no pick.
        if (view !== 'sidebar' && (await ourPane($))) $.clock.after(0, () => void closeUnwanted($))
      }
      if (!isBarShown(view, isShowing)) return beneath

      const known = await lastAnswer($, await $.session.root())
      const line = barText({
        engine: known?.state ?? 'pending',
        status: known?.status ?? null,
        counts: await read($, counts),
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
              {isTerminal && hasSidebarButton(view, seen) && (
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
      const { Box, Button, Text } = $.ui.resolve(e)
      // Above the terminal's prompt the bar belongs, not the sidebar: the pane is closed, the choice
      // kept. Another surface may seat it where it likes.
      if (e.surface === 'terminal' && e.props.placement === 'inline') {
        $.clock.after(0, () => void closePane($).catch(error => logError($, error)))

        return <Box />
      }

      const known = await lastAnswer($, await $.session.root())
      const { statusLine } = sidebarModel({
        engine: known?.state ?? 'pending',
        status: known?.status ?? null,
        at: known?.at,
        now: await $.clock.now(),
        counts: await read($, counts),
      })

      return (
        <Box flexDirection="column">
          <Box flexDirection="row" columnGap={2}>
            <Button
              key="bar"
              label="Bar"
              onPress={() => leaveSidebar($, 'line').catch(error => logError($, error))}
            />
            <Button
              key="hide"
              label="Hide"
              onPress={() => leaveSidebar($, 'off').catch(error => logError($, error))}
            />
          </Box>
          <Text wrap="truncate-end">{statusLine.text}</Text>
        </Box>
      )
    } catch (error) {
      logError($, error)

      return next(e)
    }
  })

  // The close mark means "the line bar instead". The mod's own close changes no choice.
  on('ui.close', { id: PANE }, async ($, e, next) => {
    const closed = await next(e)
    if (!isInteractive) return closed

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
