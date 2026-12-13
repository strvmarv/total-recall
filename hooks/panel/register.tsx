// hooks/panel/register.tsx — the panel mod: one line above the prompt and /total-recall-panel.
//
// Not loaded for users yet: hooks/hooks.json does not name it, and scripts/panel-mod-copy.js makes
// a copy that does. Only this file touches the mod API; the rules are in logic.js.
//
// Nothing here blocks or rewrites anything, adds to the model's context, or waits on the engine
// before letting a prompt through. A failure logs its name to the debug log and nothing else.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

// @ts-ignore: plain JavaScript without declarations, tested by logic.test.js
import { barText, countAfter, counterOf, isBarShown, isDue, parseChoice, parseStatus } from './logic.js'
import type { PanelChoice, PanelEngine } from '../../types'

const counts = atom({ plugin: 'total-recall', key: 'counts' } as const, { searches: 0, stored: 0 })
const engine = atom({ plugin: 'total-recall', key: 'engine' } as const, null)
// The choice lives in `$.store`; this copy redraws the bar when it changes.
const choice = atom({ plugin: 'total-recall', key: 'choice' } as const, null)

const USAGE = 'Usage: /total-recall-panel sidebar | line | off | status'
// There is no sidebar yet, so `sidebar` shows the line bar.
const SHOWN = {
  sidebar: 'There is no sidebar yet: showing the line bar.',
  line: 'Showing the line bar.',
  off: 'The line bar is off.',
}

// All are lost on a reload, which raises `session.start` again.
let isInteractive = false
let isRefreshing = false
// The run at a session's end came to nothing: ask again, however recent the last answer is.
let isOwed = false
// The last answer, kept here as well: /clear and /resume empty `$.state` once `session.end` has
// run, which may be before or after the answer asked for there arrives.
let latest: PanelEngine | null = null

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

async function answerCommand($: EngineInterface, args: string) {
  const word = parseChoice(args) as PanelChoice | 'status' | null
  if (word === null) return USAGE

  if (word !== 'status') {
    await choose($, word)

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
        description: 'Show or hide the total-recall bar, or print its status',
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
        await update($, counts, () => ({ searches: 0, stored: 0 }))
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
      if (!isBarShown(await chosen($))) return beneath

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
            <Box flexShrink={0}>
              <Button
                key="hide"
                label="Hide"
                onPress={() => choose($, 'off').catch(error => logError($, error))}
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
}
