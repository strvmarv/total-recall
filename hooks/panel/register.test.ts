// Run with `claude plugin test` on a copy of the plugin that loads the mod:
//   d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin test "$d"
// The hooks registered with `on` stand for Claude Code and for the engine binary.
import { expect, mock, test } from 'claude-code/testing'

const PLUGIN_TOOL = 'mcp__plugin_total-recall_total-recall__'
const STANDALONE_TOOL = 'mcp__total-recall__'
const ENGINE = '/opt/tr/binaries/darwin-arm64/total-recall'
const STATUS = '{"storage":"sqlite","pins":{"count":3,"tokens":157}}'
const SUMMARY = 'storage: sqlite\npins: 3 (~157 tokens each injection)'
const USAGE = 'Usage: /total-recall-panel sidebar | line | off | status'
const FRESH = '● total-recall · 3 pins ~157 tok · searches 0 · stored 0'
const NO_DOCK = 'The sidebar needs the fullscreen layout and at least 110 columns.'

const BAND = {
  plugin: 'total-recall',
  component: 'AbovePrompt',
  surface: 'terminal',
  props: {
    hasSurvey: false,
    isCollapsed: false,
    isWorking: false,
    maxRows: 10,
    bodyColumns: 100,
    scroll: { offset: 0, bodyRows: 10 },
    view: {},
  },
} as const

// The band as a terminal of this width draws it, in the fullscreen layout or on the main screen.
const bandAt = (columns: number, isFullscreen = true) => ({
  ...BAND,
  viewport: { columns, rows: 40, isFullscreen },
})

const PANE = {
  plugin: 'total-recall',
  component: 'Pane',
  surface: 'terminal',
  requestId: 'total-recall',
  props: {
    title: 'total-recall',
    isFocused: false,
    bodyColumns: 32,
    placement: 'dock',
    scroll: { offset: 0, bodyRows: 30 },
    view: {},
  },
} as const
const INLINE = { ...PANE, props: { ...PANE.props, placement: 'inline' } } as const

const ran = (stdout = '', exitCode = 0) => ({
  value: { exitCode, stdout, stderr: '', isStdoutTruncated: false, isStderrTruncated: false },
})
const statusOf = (pins: number) => ran(`{"storage":"sqlite","pins":{"count":${pins},"tokens":157}}`)
const barWith = (pins: number) => `● total-recall · ${pins} pins ~157 tok · searches 0 · stored 0`
const NO_PINS = '● total-recall · searches 0 · stored 0'

// What an engine that knows `panel status` answers, by the argument vector.
const answers = (argv: readonly string[]) => {
  if (argv[0] === 'node') return ran(`${ENGINE}\n`)

  return ran(argv.includes('--json') ? `${STATUS}\n` : `${SUMMARY}\n`)
}

// Claude Code and the engine beneath the mod. `run` answers `$.process.run`.
function world(on: any, { run = answers as (argv: readonly string[]) => any, stored = {} } = {}) {
  const clock = mock.clock(on, { now: 1_000_000 })
  const store = new Map<string, unknown>(Object.entries(stored))
  const runs: { argv: string[]; init?: any }[] = []
  const logs: { text: string; to: string }[] = []
  const commands: any[] = []

  on('process.run', (_: any, e: any) => {
    runs.push({ argv: [...e.argv], init: e.init })

    return run(e.argv)
  })
  let isStoreBroken = false
  const storeCalls: string[] = []
  on('store.get', (_: any, e: any) => {
    storeCalls.push(`get ${e.key}`)

    return isStoreBroken ? { deny: 'private detail' } : { value: store.get(e.key) }
  })
  on('store.set', async (_: any, e: any) => {
    storeCalls.push(`set ${e.key}`)
    await surface.storeHeld
    store.set(e.key, e.value)

    return { value: undefined }
  })
  on('command.register', (_: any, e: any) => {
    commands.push(e)

    return { value: { command: e.name } }
  })
  on('ui.log', (_: any, e: any) => {
    logs.push({ text: e.text, to: e.to })

    return { value: undefined }
  })
  // `/cd` and a worktree move take the root and the directory along; a shell `cd` only the latter.
  let root = '/work'
  let cwd = '/work'
  let isRootBroken = false
  on('session.root', () => (isRootBroken ? { deny: 'aborted' } : { value: root }))
  on('session.cwd', () => ({ value: cwd }))
  on('session.start', (_: any, e: any) => ({ cwd: e.cwd }))
  on('session.end', (_: any, e: any) => ({ sessionId: e.sessionId }))
  on('prompt.submit', (_: any, e: any) => ({ text: e.text }))
  on('turn.complete', (_: any, e: any) => ({ text: e.answer }))
  on('tool.call', (_: any, e: any) => {
    if (e.query === 'denied') return { deny: 'not allowed' }

    return { result: `ran ${e.query}`, ...(e.query === 'errored' ? { isError: true } : {}) }
  })

  const engineRuns = () => runs.filter(one => one.argv[0] !== 'node')

  const breakStore = () => {
    isStoreBroken = true
  }

  const moveTo = (dir: string) => {
    root = dir
    cwd = dir
  }
  const shellCd = (dir: string) => {
    cwd = dir
  }
  const projectDirs = () => engineRuns().map(one => one.argv.at(-1))

  const breakRoot = (isBroken: boolean) => {
    isRootBroken = isBroken
  }

  // This plugin's panes, as `$.ui.panes()` lists them, and how the surface answers an open: it
  // places the pane unless `isPlacing` is false (too narrow for one nobody asked for). With
  // `isSwallowed` another plugin's `ui.open` hook answers, and nothing is opened.
  const panes: { id: string; title: string; isShown: boolean; isFocused: boolean; isPlaced: boolean }[] = []
  const surface = {
    isPlacing: true,
    isFailing: false,
    isSwallowed: false,
    held: null as Promise<void> | null,
    storeHeld: null as Promise<void> | null,
  }
  const opens: any[] = []
  const closes: string[] = []
  const toasts: string[] = []
  on('ui.panes', () => ({ value: panes.map(one => ({ ...one })) }))
  on('ui.open', async (_: any, e: any) => {
    opens.push(e)
    await surface.held
    if (surface.isFailing) return { deny: 'private detail' }
    if (surface.isSwallowed) return { value: { isPlaced: false, reason: 'answered above' } }
    const pane = { id: e.id, title: e.title, isShown: true, isFocused: false, isPlaced: surface.isPlacing }
    panes.splice(0, panes.length, pane)

    return { value: surface.isPlacing ? { isPlaced: true } : { isPlaced: false, reason: 'narrow' } }
  })
  on('ui.close', (_: any, e: any) => {
    closes.push(e.origin.kind)
    panes.splice(0, panes.length)

    return { value: undefined }
  })
  on('ui.toast', (_: any, e: any) => {
    toasts.push(e.text)

    return { value: undefined }
  })

  return { panes, surface, opens, closes, toasts, clock, store, storeCalls, breakStore, breakRoot, moveTo, shellCd, projectDirs, runs, engineRuns, logs, commands }
}

// Every `$.state` write; the kit takes one `state.set` hook from a test.
function recordWrites(on: any) {
  const writes: { key: string; value: unknown }[] = []
  on('state.set', (_: any, e: any, next: any) => {
    writes.push({ key: e.key, value: e.value })

    return next(e)
  })

  return writes
}

// `$.state` held by the test, so that it can be emptied as /clear and /resume empty it.
function emptiableState(on: any, seed: Record<string, unknown> = {}) {
  const held = new Map<string, { value: unknown; version: number }>(
    Object.entries(seed).map(([key, value]) => [key, { value, version: 1 }]),
  )
  const at = (key: string) => held.get(key) ?? { value: undefined, version: 0 }
  on('state.get', (_: any, e: any) => ({ value: at(e.key) }))
  on('state.set', (_: any, e: any) => {
    const { version } = at(e.key)
    if (e.ifVersion !== undefined && e.ifVersion !== version) return { value: { isSet: false, version } }
    held.set(e.key, { value: e.value, version: version + 1 })

    return { value: { isSet: true, version: version + 1 } }
  })

  return () => held.clear()
}

const start = ($: any, isInteractive = true) =>
  $.session.start({ cwd: '/work', surface: isInteractive ? 'terminal' : null, isInteractive })
const prompt = ($: any) => $.prompt.submit({ text: 'hi', origin: { kind: 'composer' } })
const complete = ($: any) =>
  $.turn.complete({ answer: 'done', durationMs: 1, isAborted: false, turnId: 't', reason: 'answered' })
// Typed at the terminal, on the main screen, unless told otherwise.
const command = ($: any, args: string, presentation = { isFullscreen: false, columns: 80 }, kind = 'composer') =>
  $.command.run({ command: 'total-recall-panel', args, presentation, origin: { kind } })
const WIDE = { isFullscreen: true, columns: 160 }
const end = ($: any, reason: string) => $.session.end({ reason, sessionId: 's', resume: { id: 's' } })
const call = ($: any, tool: string, query = 'q') => $.tool.call({ tool, query })

const barOf = async (ui: any) => (await ui.find({ type: 'Text', text: /total-recall/ }))?.text
// A fresh drawing of the band, then taken down again.
const bar = async ($: any) => {
  const ui = await $.ui.mount(BAND)
  const text = await barOf(ui)
  await ui.unmount()

  return text
}
// Another plugin closing the pane. The kit raises no close of the person's: every `ui.close` it can
// cause reads `plugin`, so what the close mark saves is tested on the rule, in logic.test.js.
const CLOSER = {
  name: 'closer',
  register: (on: any) => {
    on('command.run', { command: 'close-it' }, async ($: any) => {
      await $.ui.close({ id: 'total-recall' })

      return { text: 'closed' }
    })
  },
}
const otherClose = ($: any) => $.command.run({ command: 'close-it', args: '' })
// A drawing of the band, what it opens or closes outside itself done, then taken down again.
const draw = async ($: any, clock: any, columns: number, isFullscreen = true) => {
  const ui = await $.ui.mount(bandAt(columns, isFullscreen))
  await clock.settle()
  const seen = {
    text: await barOf(ui),
    buttons: (await ui.findAll({ type: 'Button' })).map((one: any) => one.text),
  }
  await ui.unmount()

  return seen
}
const NO_BAR = { text: undefined, buttons: [] }
const BAR = { text: FRESH, buttons: ['Hide'] }
const WAITING_BAR = { text: FRESH, buttons: ['Sidebar', 'Hide'] }
// A started session with the sidebar docked on a 160-column terminal.
const docked = async ($: any, on: any) => {
  const the = world(on)
  await start($)
  await the.clock.settle()
  await draw($, the.clock, 160)
  expect(the.opens).toHaveLength(1)

  return the
}

test('the bar shows pins and counts once the engine answers', async ($, on) => {
  let release = () => {}
  const held = new Promise<void>(resolve => {
    release = resolve
  })
  const { clock, runs, engineRuns, commands } = world(on, {
    run: argv => (argv[0] === 'node' ? answers(argv) : held.then(() => answers(argv))),
  })
  await start($)
  await clock.settle()

  expect(commands.map(one => one.name)).toEqual(['total-recall-panel'])
  const ui = await $.ui.mount(BAND)
  expect(await barOf(ui)).toBe('● total-recall · searches 0 · stored 0')
  // What else is drawn above the prompt stays.
  expect(JSON.stringify(await ui.drawn())).toContain('"type":"engine"')

  release()
  await clock.settle()
  expect(await barOf(ui)).toBe(FRESH)

  expect(runs[0]?.argv).toHaveLength(2)
  expect(runs[0]?.argv[0]).toBe('node')
  expect(runs[0]?.argv[1]).toEndWith('/hooks/engine-path.js')
  expect(runs[1]?.argv).toEqual([ENGINE, 'panel', 'status', '--json', '--project-dir', '/work'])
  expect(runs[1]?.init).toEqual({ timeoutMs: 10000 })
  // Bare `node` is looked up from the plugin's directory, never the project's.
  expect(runs[0]?.init).toEqual({ cwd: runs[0]?.argv[1]?.slice(0, -'/hooks/engine-path.js'.length) })
  expect(engineRuns()).toHaveLength(1)
})

// Claude Code may draw the band before it raises `session.start`, and nothing about that early
// drawing says to draw it again.
test('a band drawn before the session starts shows the bar afterwards', async ($, on) => {
  const { clock } = world(on)
  const ui = await $.ui.mount(BAND)
  expect(await barOf(ui)).toBeUndefined()

  await start($)
  await clock.settle()

  expect(await barOf(ui)).toBe(FRESH)
})

// After a reload of the mod the state may hold a fresh status, so nothing is asked or written.
test('a band drawn before a reloaded mod starts shows the bar with the status it kept', async ($, on) => {
  const kept = { state: 'ready', status: JSON.parse(STATUS), dir: '/work', at: 999_000 }
  on('state.get', ($$: any, e: any, next: any) =>
    e.key === 'engine' ? { value: { value: kept, version: 1 } } : next(e),
  )
  const { clock, runs } = world(on)
  const ui = await $.ui.mount(BAND)
  expect(await barOf(ui)).toBeUndefined()

  await start($)
  await clock.settle()

  expect(runs).toHaveLength(0)
  expect(await barOf(ui)).toBe(FRESH)
})

// A value stored by the mod as it was before it kept the directory: nothing says whose pins it has.
test('a status stored without its directory is not drawn and is asked again', async ($, on) => {
  emptiableState(on, { engine: { state: 'ready', status: JSON.parse(STATUS), at: 999_000 } })
  let release = () => {}
  const held = new Promise<void>(resolve => {
    release = resolve
  })
  const { clock, engineRuns } = world(on, {
    run: argv => (argv[0] === 'node' ? answers(argv) : held.then(() => statusOf(4))),
  })
  await start($)
  await clock.settle()

  expect(engineRuns()).toHaveLength(1)
  expect(await bar($)).toBe(NO_PINS)
  release()
  await clock.settle()
  expect(await bar($)).toBe(barWith(4))
})

test('a status for another directory is not drawn, and the next prompt asks for this one', async ($, on) => {
  let count = 3
  const { clock, moveTo, projectDirs } = world(on, {
    run: argv => (argv[0] === 'node' ? answers(argv) : statusOf(count++)),
  })
  await start($)
  await clock.settle()

  moveTo('/other')
  expect(await bar($)).toBe(NO_PINS)

  // Well inside the minute after a success.
  await clock.advance(1_000)
  await prompt($)
  await clock.settle()
  expect(projectDirs()).toEqual(['/work', '/other'])
  expect(await bar($)).toBe(barWith(4))

  await prompt($)
  await clock.settle()
  expect(projectDirs()).toHaveLength(2)
})

test('a shell cd neither hides the pins nor asks again', async ($, on) => {
  const { clock, shellCd, projectDirs, runs } = world(on)
  await start($)
  await clock.settle()

  shellCd('/work/sub')
  expect(await bar($)).toBe(FRESH)

  await clock.advance(1_000)
  await prompt($)
  await complete($)
  await clock.settle()
  expect(projectDirs()).toEqual(['/work'])

  // What is asked is about the project's root, not where the shell stands.
  await clock.advance(60_000)
  await prompt($)
  await clock.settle()
  expect(projectDirs()).toEqual(['/work', '/work'])

  await command($, 'status')
  expect(runs.at(-1)?.argv.at(-1)).toBe('/work')
})

test('a run in flight for the old directory does not leave the new one fresh', async ($, on) => {
  let release = () => {}
  let count = 3
  const { clock, moveTo, projectDirs } = world(on, {
    run: argv => {
      if (argv[0] === 'node') return answers(argv)
      const answer = statusOf(count++)

      return new Promise(resolve => {
        release = () => resolve(answer)
      })
    },
  })
  await start($)
  await clock.settle()

  // Resumed elsewhere while the first run is still out: no second one starts beside it.
  moveTo('/other')
  await end($, 'resume')
  await clock.settle()
  release()
  await clock.settle()
  expect(projectDirs()).toEqual(['/work'])
  expect(await bar($)).toBe(NO_PINS)

  await prompt($)
  await clock.settle()
  release()
  await clock.settle()
  expect(projectDirs()).toEqual(['/work', '/other'])
  expect(await bar($)).toBe(barWith(4))
})

// The call that ends a session is cut short after 1.5 s, and a run it started may fail for that
// alone: the call rejects, or the killed child reads as exit 1.
for (const [how, cut] of [['rejected', () => ({ deny: 'aborted' })], ['killed', () => ran('', 1)]] as const) {
  test(`a status run ${how} at a clear or a resume keeps the last status, and the next prompt asks again`, async ($, on) => {
    const empty = emptiableState(on)
    let cutAt: 'lookup' | 'status' | null = null
    let count = 3
    const { clock, runs, engineRuns } = world(on, {
      run: argv => {
        if (cutAt === (argv[0] === 'node' ? 'lookup' : 'status')) return cut()

        return argv[0] === 'node' ? answers(argv) : statusOf(count++)
      },
    })
    await start($)
    await clock.settle()

    for (const [reason, at, kept] of [['clear', 'lookup', 3], ['resume', 'status', 4]] as const) {
      cutAt = at
      const before = runs.length
      await clock.advance(1_000)
      await end($, reason)
      await clock.settle()
      empty()
      expect(runs.length).toBeGreaterThan(before)
      expect(await bar($)).toBe(barWith(kept))

      cutAt = null
      await prompt($)
      await clock.settle()
      expect(await bar($)).toBe(barWith(kept + 1))

      const asked = engineRuns().length
      await prompt($)
      await clock.settle()
      expect(engineRuns()).toHaveLength(asked)
    }
  })
}

// The cut can fall on any call of the run, not only on the two processes.
test('a run cut short before it reached the engine is asked again at the next prompt', async ($, on) => {
  const { clock, breakRoot, engineRuns } = world(on)
  await start($)
  await clock.settle()

  breakRoot(true)
  await end($, 'clear')
  await clock.settle()
  breakRoot(false)
  expect(engineRuns()).toHaveLength(1)

  await clock.advance(1_000)
  await prompt($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(2)
})

test('a prompt or a finished turn asks again only once the answer is old', async ($, on) => {
  const { clock, engineRuns } = world(on)
  await start($)
  await clock.settle()

  await clock.advance(59_999)
  await prompt($)
  await complete($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(1)

  await clock.advance(1)
  await prompt($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(2)

  await clock.advance(60_000)
  await complete($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(3)
})

test('a failed status is asked again after ten seconds and its values come back', async ($, on) => {
  let isBroken = false
  const { clock, engineRuns } = world(on, {
    run: argv => (argv[0] !== 'node' && isBroken ? ran('', 1) : answers(argv)),
  })
  await start($)
  await clock.settle()
  expect(await bar($)).toBe(FRESH)

  isBroken = true
  await clock.advance(60_000)
  await prompt($)
  await clock.settle()
  // The earlier pins are dropped.
  expect(await bar($)).toBe('● total-recall · status unavailable · searches 0 · stored 0')

  isBroken = false
  await clock.advance(10_000)
  await prompt($)
  await clock.settle()
  expect(await bar($)).toBe(FRESH)
  expect(engineRuns()).toHaveLength(3)
})

test('a successful search under either prefix counts; an errored one does not', async ($, on) => {
  const { clock } = world(on)
  await start($)
  await clock.settle()
  const ui = await $.ui.mount(BAND)

  const first = await call($, `${PLUGIN_TOOL}memory_search`)
  await call($, `${STANDALONE_TOOL}kb_search`)
  await call($, `${PLUGIN_TOOL}memory_store`)
  const errored = await call($, `${PLUGIN_TOOL}memory_search`, 'errored')
  const denied = await call($, `${STANDALONE_TOOL}memory_store`, 'denied')
  await call($, 'Bash')

  expect(await barOf(ui)).toBe('● total-recall · 3 pins ~157 tok · searches 2 · stored 1')
  // The results are passed on as they came.
  expect(first).toMatchObject({ result: 'ran q' })
  expect(errored).toMatchObject({ result: 'ran errored', isError: true })
  expect(denied).toMatchObject({ deny: 'not allowed' })
})

test('calls that finish together are all counted', async ($, on) => {
  const { clock } = world(on)
  await start($)
  await clock.settle()

  await Promise.all([1, 2, 3, 4, 5].map(() => call($, `${PLUGIN_TOOL}memory_search`)))

  expect(await bar($)).toBe('● total-recall · 3 pins ~157 tok · searches 5 · stored 0')
})

test('clear and resume set the counts back to zero', async ($, on) => {
  const writes = recordWrites(on)
  const { clock } = world(on)
  await start($)
  await clock.settle()
  const ui = await $.ui.mount(BAND)

  for (const reason of ['clear', 'resume']) {
    await call($, `${PLUGIN_TOOL}memory_search`)
    await call($, `${PLUGIN_TOOL}memory_store`)
    expect(await barOf(ui)).toBe('● total-recall · 3 pins ~157 tok · searches 1 · stored 1')
    await end($, reason)
    expect(await barOf(ui)).toBe(FRESH)
    const reset = writes.filter(one => one.key === 'counts').at(-1)?.value
    expect(reset).toEqual({ searches: 0, used: 0, stored: 0 })
  }

  await call($, `${PLUGIN_TOOL}memory_search`)
  await end($, 'other')
  expect(await barOf(ui)).toBe('● total-recall · 3 pins ~157 tok · searches 1 · stored 0')
})

test('a plugin root with spaces reaches the engine as one argument', async ($, on) => {
  const spaced = '/Users/a b/my plugins/total recall/binaries/darwin-arm64/total-recall'
  const { clock, runs } = world(on, {
    run: argv => (argv[0] === 'node' ? ran(`${spaced}\n`) : answers(argv)),
  })
  await start($)
  await clock.settle()
  await command($, 'status')

  // By argument vector: the root's script is one argument, the printed path is the executable.
  expect(runs[0]?.argv).toHaveLength(2)
  expect(runs[0]?.argv[1]).toEndWith('/hooks/engine-path.js')
  expect(runs.filter(one => one.argv[0] !== 'node').map(one => one.argv[0])).toEqual([spaced, spaced])
})

test('no engine reads "engine not installed yet"', async ($, on) => {
  const { clock, engineRuns } = world(on, { run: () => ran('') })
  await start($)
  await clock.settle()

  expect(await bar($)).toBe('● total-recall · engine not installed yet · searches 0 · stored 0')
  expect((await command($, 'status')).text).toBe('engine not installed yet')
  expect(engineRuns()).toHaveLength(0)
})

test('an engine without the command reads "status unavailable"', async ($, on) => {
  const { clock } = world(on, {
    run: argv => (argv[0] === 'node' ? answers(argv) : ran('', 2)),
  })
  await start($)
  await clock.settle()

  expect(await bar($)).toBe('● total-recall · status unavailable · searches 0 · stored 0')
  expect((await command($, 'status')).text).toBe('status unavailable')
})

test('a status that is not the expected JSON, or no node, reads "status unavailable"', async ($, on) => {
  let isNodeBroken = false
  const { clock } = world(on, {
    run: argv => {
      if (argv[0] === 'node') return isNodeBroken ? ran(`${ENGINE}\n`, 1) : answers(argv)

      return ran('oops')
    },
  })
  await start($)
  await clock.settle()
  expect(await bar($)).toBe('● total-recall · status unavailable · searches 0 · stored 0')

  isNodeBroken = true
  expect((await command($, 'status')).text).toBe('status unavailable')
})

test('two prompts while one status runs start one process', async ($, on) => {
  let release = () => {}
  const held = new Promise<void>(resolve => {
    release = resolve
  })
  const { clock, runs, engineRuns } = world(on, {
    run: argv => (argv[0] === 'node' ? answers(argv) : held.then(() => answers(argv))),
  })
  await start($)
  await clock.settle()

  await Promise.all([prompt($), prompt($)])
  await complete($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(1)
  expect(runs).toHaveLength(2)

  release()
  await clock.settle()
  await clock.advance(60_000)
  await prompt($)
  await clock.settle()
  expect(engineRuns()).toHaveLength(2)
})

test('two prompts at once, with nothing running, start one process', async ($, on) => {
  const { clock, engineRuns } = world(on)
  await start($)
  await clock.settle()
  await clock.advance(60_000)

  await Promise.all([prompt($), prompt($), prompt($)])
  await clock.settle()

  expect(engineRuns()).toHaveLength(2)
})

test('an engine that never answers holds up no prompt', async ($, on) => {
  const { clock, runs } = world(on, { run: () => new Promise(() => {}) })

  await start($)
  expect(await prompt($)).toMatchObject({ text: 'hi' })
  expect(await complete($)).toMatchObject({ text: 'done' })
  expect(await call($, `${PLUGIN_TOOL}memory_search`)).toMatchObject({ result: 'ran q' })
  await clock.settle()

  expect(runs).toHaveLength(1)
  expect(await bar($)).toBe('● total-recall · searches 1 · stored 0')
})

// Claude Code empties `$.state` once `session.end` has run, and raises no `session.start`. The
// status asked for there may arrive on either side of that.
for (const isAnswerFirst of [false, true]) {
  const when = isAnswerFirst ? 'before' : 'after'

  test(`after a clear or a resume the pins come back, the answer arriving ${when} the state is emptied`, async ($, on) => {
    const empty = emptiableState(on)
    let count = 3
    let release = () => {}
    const { clock, engineRuns } = world(on, {
      run: argv => {
        if (argv[0] === 'node') return answers(argv)
        const answer = ran(`{"storage":"sqlite","pins":{"count":${count++},"tokens":157}}`)

        return new Promise(resolve => {
          release = () => resolve(answer)
        })
      },
    })
    await start($)
    await clock.settle()
    release()
    await clock.settle()
    expect(await bar($)).toBe(FRESH)

    // Well inside the minute after a success: the end of the session asks all the same.
    for (const [reason, pins] of [['clear', 4], ['resume', 5]] as const) {
      await clock.advance(1_000)
      await end($, reason)
      await clock.settle()
      expect(engineRuns()).toHaveLength(pins - 2)
      if (!isAnswerFirst) empty()
      release()
      await clock.settle()
      if (isAnswerFirst) empty()
      expect(await bar($)).toBe(`● total-recall · ${pins} pins ~157 tok · searches 0 · stored 0`)

      // That answer counts as the last one: the next prompt does not ask again.
      await prompt($)
      await clock.settle()
      expect(engineRuns()).toHaveLength(pins - 2)
    }

    await end($, 'other')
    await clock.settle()
    expect(engineRuns()).toHaveLength(3)
  })
}

// Here the prompt, the finished turn or the session's end starts the run that does not answer.
test('a prompt, a finished turn or a session end that starts a status run does not wait for it', async ($, on) => {
  let isHeld = false
  let release = () => {}
  const { clock, engineRuns } = world(on, {
    run: argv => {
      if (argv[0] === 'node' || !isHeld) return answers(argv)

      return new Promise(resolve => {
        release = () => resolve(answers(argv))
      })
    },
  })
  await start($)
  await clock.settle()
  isHeld = true

  const sends = [
    [prompt, { text: 'hi' }],
    [complete, { text: 'done' }],
    [($: any) => end($, 'clear'), { sessionId: 's' }],
    [($: any) => end($, 'resume'), { sessionId: 's' }],
  ] as const
  for (const [send, expected] of sends) {
    await clock.advance(60_000)
    let isThrough = false
    const sent = send($).then((result: any) => {
      isThrough = true

      return result
    })
    await clock.settle()
    expect(isThrough).toBe(true)
    release()
    expect(await sent).toMatchObject(expected)
    await clock.settle()
  }

  expect(engineRuns()).toHaveLength(5)
})

test('a non-interactive session runs no process and draws nothing', { plugins: [CLOSER] }, async ($, on) => {
  const { clock, runs, store, storeCalls, opens, closes, panes } = world(on)
  await start($, false)
  await prompt($)
  await clock.advance(120_000)
  await complete($)
  await end($, 'clear')
  await clock.settle()

  // The typed command too: nothing is read, stored or said.
  for (const args of ['status', 'off', 'line', 'sidebar', 'nonsense']) {
    const answer = await command($, args, WIDE)
    expect(answer.isTextDisplayOnly).toBe(true)
    expect(answer.text).toBeUndefined()
  }

  expect(runs).toHaveLength(0)
  const ui = await $.ui.mount(bandAt(160))
  expect(await ui.findAll({ type: 'Text' })).toEqual([])
  expect(await ui.findAll({ type: 'Button' })).toEqual([])
  // Nor is a pane opened, or one that is up closed or drawn.
  panes.push({ id: 'total-recall', title: 'total-recall', isShown: true, isFocused: false, isPlaced: true })
  const pane = await $.ui.mount(INLINE)
  expect(await pane.findAll({ type: 'Button' })).toEqual([])
  await clock.settle()
  expect(opens).toHaveLength(0)
  expect(closes).toEqual([])
  // Another's close of it stores nothing either.
  await otherClose($)
  await clock.settle()
  expect(storeCalls).toEqual([])
  expect(store.size).toBe(0)
})

test('off hides the bar, and the choice is stored', async ($, on) => {
  const { clock, store } = world(on)
  await start($)
  await clock.settle()
  const ui = await $.ui.mount(BAND)
  expect(await barOf(ui)).toBe(FRESH)

  expect((await command($, 'off')).text).toBe('The panel is off.')
  expect(store.get('choice')).toBe('off')
  expect(await barOf(ui)).toBeUndefined()
  expect(await ui.find({ type: 'Button' })).toBeUndefined()

  expect((await command($, ' Line ')).text).toBe('Showing the line bar.')
  expect(store.get('choice')).toBe('line')
  expect(await barOf(ui)).toBe(FRESH)

  expect((await command($, 'sidebar')).text).toBe(NO_DOCK)
  expect(store.get('choice')).toBe('sidebar')
  expect(await barOf(ui)).toBe(FRESH)
})

test('status answers with the engine text, for the person only', async ($, on) => {
  const { clock, runs } = world(on)
  await start($)
  await clock.settle()

  const answer = await command($, 'status')

  expect(answer.text).toBe(SUMMARY)
  expect(answer.isTextDisplayOnly).toBe(true)
  expect(answer.context).toBeUndefined()
  expect(runs.at(-1)?.argv).toEqual([ENGINE, 'panel', 'status', '--project-dir', '/work'])
  expect(runs.at(-1)?.init).toEqual({ timeoutMs: 10000 })
  for (const args of ['sidebar', 'line', 'off', 'nonsense']) {
    expect((await command($, args)).isTextDisplayOnly).toBe(true)
  }
})

test('an unknown word prints the usage', async ($, on) => {
  const { clock, store, runs } = world(on)
  await start($)
  await clock.settle()
  const before = runs.length

  for (const args of ['', 'on', 'sidebar now']) {
    expect((await command($, args)).text).toBe(USAGE)
  }
  expect(store.has('choice')).toBe(false)
  expect(runs).toHaveLength(before)
})

test('a survey keeps the band to itself', async ($, on) => {
  const { clock } = world(on)
  await start($)
  await clock.settle()

  const ui = await $.ui.mount({ ...BAND, props: { ...BAND.props, hasSurvey: true } })

  expect(await ui.findAll({ type: 'Text' })).toEqual([])
  expect(await ui.findAll({ type: 'Button' })).toEqual([])
  expect(JSON.stringify(await ui.drawn())).toContain('"type":"engine"')
})

test('the bar truncates at the end and keeps Hide', async ($, on) => {
  const { clock } = world(on)
  await start($)
  await clock.settle()

  const ui = await $.ui.mount({ ...BAND, props: { ...BAND.props, bodyColumns: 24 } })

  expect((await ui.find({ type: 'Text', text: /total-recall/ }))?.props.wrap).toBe('truncate-end')
  expect((await ui.find({ type: 'Button', key: 'hide' }))?.text).toBe('Hide')
  // The text's box gives way and the button's does not.
  const boxes = await ui.findAll({ type: 'Box' })
  expect(boxes.filter(box => box.props.flexShrink === 1).map(box => box.text)).toEqual([FRESH])
  expect(boxes.filter(box => box.props.flexShrink === 0).map(box => box.text)).toEqual(['Hide'])
})

test('off holds when the choice is unset in state, as after a clear', async ($, on) => {
  on('state.get', ($$: any, e: any, next: any) =>
    e.key === 'choice' ? { value: { value: undefined, version: 0 } } : next(e),
  )
  const { clock, store } = world(on, { stored: { choice: 'off' } })
  await start($)
  await clock.settle()

  expect(await bar($)).toBeUndefined()
  store.set('choice', 'line')
  expect(await bar($)).toBe(FRESH)
  // A value this version does not know reads as the default.
  store.set('choice', 'bogus')
  expect(await bar($)).toBe(FRESH)
})

test('pressing Hide stores off and the bar goes', async ($, on) => {
  const { clock, store } = world(on, { stored: { choice: 'line' } })
  await start($)
  await clock.settle()
  const ui = await $.ui.mount(BAND)

  await ui.press({ key: 'hide' })

  expect(store.get('choice')).toBe('off')
  expect(await barOf(ui)).toBeUndefined()
  expect(await bar($)).toBeUndefined()
})

test('a failing engine run or store read logs the name and lets the call through', async ($, on) => {
  const { clock, logs, breakStore } = world(on, { run: () => ({ deny: 'private detail' }) })
  const line = { text: 'total-recall panel: HooksError', to: 'debug' }

  await start($)
  expect(await prompt($)).toMatchObject({ text: 'hi' })
  await clock.settle()
  expect(logs).toEqual([line])
  expect(await bar($)).toBe('● total-recall · status unavailable · searches 0 · stored 0')

  logs.length = 0
  expect((await command($, 'status')).text).toBe('status unavailable')
  expect(logs).toEqual([line])

  logs.length = 0
  breakStore()
  const ui = await $.ui.mount(BAND)
  expect(await barOf(ui)).toBeUndefined()
  expect(JSON.stringify(await ui.drawn())).toContain('"type":"engine"')
  expect(logs).toEqual([line])
})

test('a count or a choice that cannot be written blocks nothing', async ($, on) => {
  on('state.set', () => ({ deny: 'private detail' }))
  const { clock, logs } = world(on)
  await start($)
  await clock.settle()
  logs.length = 0

  expect(await call($, `${PLUGIN_TOOL}memory_search`)).toMatchObject({ result: 'ran q' })
  expect(await end($, 'clear')).toMatchObject({ sessionId: 's' })
  const answer = await command($, 'off')
  await clock.settle()

  expect(answer.isTextDisplayOnly).toBe(true)
  // The count, the reset, the status the end asked for, and the choice.
  expect(logs.map(one => one.text)).toEqual(Array(4).fill('total-recall panel: HooksError'))
})

test('a wide fullscreen drawing opens the pane once and the bar leaves when it is placed', async ($, on) => {
  const { clock, opens } = world(on)
  await start($)
  await clock.settle()

  const ui = await $.ui.mount(bandAt(160))
  await clock.settle()

  expect(opens).toHaveLength(1)
  expect(opens[0]).toMatchObject({ id: 'total-recall', title: 'total-recall', columns: 34 })
  // Unasked: the keyboard stays where it is.
  expect(opens[0].focus).toBeUndefined()
  expect(await barOf(ui)).toBeUndefined()
  expect(await ui.findAll({ type: 'Button' })).toEqual([])
  expect(JSON.stringify(await ui.drawn())).toContain('"type":"engine"')
  await ui.unmount()

  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(1)
})

test('two drawings before the open resolves open one pane', async ($, on) => {
  const { clock, opens, surface } = world(on)
  await start($)
  await clock.settle()
  let release = () => {}
  surface.held = new Promise<void>(resolve => {
    release = resolve
  })

  const first = await $.ui.mount(bandAt(160))
  const second = await $.ui.mount(bandAt(160))
  await clock.settle()
  expect(opens).toHaveLength(1)
  // The bar stands until the pane is placed.
  expect(await barOf(second)).toBe(FRESH)

  release()
  await clock.settle()
  expect(opens).toHaveLength(1)
  expect(await barOf(first)).toBeUndefined()
  expect(await barOf(second)).toBeUndefined()
})

test('the main screen, or under 110 columns, never opens a pane', async ($, on) => {
  const { clock, opens } = world(on)
  await start($)
  await clock.settle()

  expect(await draw($, clock, 200, false)).toEqual(BAR)
  expect(await draw($, clock, 109)).toEqual(BAR)
  // A drawing whose surface has measured nothing says nothing about the layout.
  expect(await bar($)).toBe(FRESH)
  await clock.settle()
  expect(opens).toHaveLength(0)

  await draw($, clock, 110)
  expect(opens).toHaveLength(1)
})

test('a pane that waits for width leaves the bar, with a Sidebar button that opens it', async ($, on) => {
  const { clock, store, opens, toasts, surface } = world(on)
  await start($)
  await clock.settle()
  surface.isPlacing = false

  expect(await draw($, clock, 125)).toEqual(WAITING_BAR)
  expect(await draw($, clock, 125)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(1)

  // The person's own open is placed at any width, listed pane or not.
  surface.isPlacing = true
  const ui = await $.ui.mount(bandAt(125))
  await ui.press({ key: 'sidebar' })
  await clock.settle()
  expect(opens).toHaveLength(2)
  expect(store.get('choice')).toBe('sidebar')
  expect(toasts).toEqual([])
  expect(await barOf(ui)).toBeUndefined()
})

test('a drawing while docked, reporting a narrow transcript, closes nothing', async ($, on) => {
  const { clock, opens, closes } = await docked($, on)

  expect(await draw($, clock, 90)).toEqual(NO_BAR)
  expect(await draw($, clock, 125)).toEqual(NO_BAR)

  expect(closes).toEqual([])
  expect(opens).toHaveLength(1)
})

test('after a clear with the pane docked the bar stays away; a waiting pane that becomes placed takes the bar away', async ($, on) => {
  const empty = emptiableState(on)
  const { clock, opens, closes, panes } = await docked($, on)

  await end($, 'clear')
  await clock.settle()
  empty()
  expect(await draw($, clock, 125)).toEqual(NO_BAR)
  expect(opens).toHaveLength(1)

  const pane = panes[0]!
  pane.isPlaced = false
  expect(await draw($, clock, 125)).toEqual({ text: FRESH, buttons: ['Sidebar', 'Hide'] })
  // The terminal widens and the engine places it by itself.
  pane.isPlaced = true
  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(1)
  expect(closes).toEqual([])
})

test('a sidebar behind another pane\'s tab counts as docked', async ($, on) => {
  const { clock, opens, panes } = world(on)
  panes.push({ id: 'total-recall', title: 'total-recall', isShown: false, isFocused: false, isPlaced: true })
  await start($)
  await clock.settle()

  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(0)
})

test('a pane seated inline draws nothing and is closed, the choice kept', async ($, on) => {
  const { clock, store, opens, closes, panes } = await docked($, on)
  // Narrowed: the band is drawn again, then the pane in its new seat.
  const band = await $.ui.mount(bandAt(100))
  await clock.settle()
  expect(await barOf(band)).toBeUndefined()

  const pane = await $.ui.mount(INLINE)
  expect(await pane.findAll({ type: 'Text' })).toEqual([])
  expect(await pane.findAll({ type: 'Button' })).toEqual([])
  await clock.settle()

  expect(closes).toEqual(['plugin'])
  expect(panes).toEqual([])
  expect(store.has('choice')).toBe(false)
  expect(await barOf(band)).toBe(FRESH)
  expect(opens).toHaveLength(1)
  await pane.unmount()
  await band.unmount()

  // Widening opens it again.
  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(2)
})

test('the pane header\'s Bar and Hide follow the choice', async ($, on) => {
  const { clock, store, opens, closes } = await docked($, on)
  const pane = await $.ui.mount(PANE)

  expect((await pane.findAll({ type: 'Button' })).map(one => one.text)).toEqual(['Bar', 'Hide'])
  expect((await pane.find({ type: 'Text', text: /ready/ }))?.text).toBe('● ready · sqlite')

  await pane.press({ key: 'bar' })
  await clock.settle()
  expect(store.get('choice')).toBe('line')
  expect(closes).toEqual(['plugin'])
  // The bar is back, and the wide drawing opens nothing.
  expect(await draw($, clock, 160)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(1)

  const band = await $.ui.mount(bandAt(160))
  await band.press({ key: 'sidebar' })
  await clock.settle()
  expect(opens).toHaveLength(2)
  await band.unmount()

  await pane.press({ key: 'hide' })
  await clock.settle()
  expect(store.get('choice')).toBe('off')
  expect(closes).toEqual(['plugin', 'plugin'])
  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(2)
})

test('a close that is not the person\'s saves no choice', { plugins: [CLOSER] }, async ($, on) => {
  const { clock, store, opens, closes } = await docked($, on)
  const band = await $.ui.mount(bandAt(160))
  await clock.settle()
  expect(await barOf(band)).toBeUndefined()

  await otherClose($)
  await clock.settle()

  expect(closes).toEqual(['plugin'])
  expect(store.has('choice')).toBe(false)
  // The choice stands, so the band drawn again opens it again.
  expect(opens).toHaveLength(2)
})

test('off and line close the pane; sidebar on the main screen says why it cannot dock', async ($, on) => {
  const { clock, store, opens, closes, toasts, panes } = await docked($, on)

  expect((await command($, 'off', WIDE)).text).toBe('The panel is off.')
  await clock.settle()
  expect(closes).toEqual(['plugin'])
  expect(panes).toEqual([])
  expect(await draw($, clock, 160)).toEqual(NO_BAR)

  expect((await command($, 'sidebar', WIDE)).text).toBe('Showing the sidebar.')
  await clock.settle()
  expect(opens).toHaveLength(2)

  expect((await command($, 'line', WIDE)).text).toBe('Showing the line bar.')
  await clock.settle()
  expect(closes).toEqual(['plugin', 'plugin'])
  expect(store.get('choice')).toBe('line')
  expect(await draw($, clock, 160)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(2)

  for (const presentation of [{ isFullscreen: false, columns: 200 }, { isFullscreen: true, columns: 109 }]) {
    await command($, 'line', presentation)
    expect((await command($, 'sidebar', presentation)).text).toBe(NO_DOCK)
    expect(store.get('choice')).toBe('sidebar')
  }
  await clock.settle()
  expect(opens).toHaveLength(2)

  // The bar's button says the same in a toast.
  await command($, 'line', WIDE)
  const band = await $.ui.mount(bandAt(90))
  await band.press({ key: 'sidebar' })
  await clock.settle()
  expect(toasts).toEqual([NO_DOCK])
  expect(store.get('choice')).toBe('sidebar')
  expect(opens).toHaveLength(2)
})

test('a failing open leaves the bar, is tried once across several drawings, and again after a width change', async ($, on) => {
  const { clock, logs, opens, surface } = world(on)
  await start($)
  await clock.settle()
  surface.isFailing = true

  for (let drawing = 0; drawing < 3; drawing++) expect(await draw($, clock, 160)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(1)
  expect(logs).toEqual([{ text: 'total-recall panel: HooksError', to: 'debug' }])

  expect(await draw($, clock, 150)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(2)

  // The person asks: tried again at the same width.
  expect((await command($, 'sidebar', { isFullscreen: true, columns: 150 })).text)
    .toBe('The panel command failed.')
  await clock.settle()
  expect(opens).toHaveLength(3)
  expect(await draw($, clock, 150)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(3)

  surface.isFailing = false
  expect((await command($, 'sidebar', { isFullscreen: true, columns: 150 })).text).toBe('Showing the sidebar.')
  await clock.settle()
  expect(opens).toHaveLength(4)
  expect(await draw($, clock, 150)).toEqual(NO_BAR)
})

test('a Hide or a command that lands while an open is pending closes the pane it opens', async ($, on) => {
  const { clock, opens, closes, panes, surface } = world(on)
  await start($)
  await clock.settle()
  let release = () => {}
  surface.held = new Promise<void>(resolve => {
    release = resolve
  })

  const ui = await $.ui.mount(bandAt(160))
  await clock.settle()
  expect(opens).toHaveLength(1)
  await ui.press({ key: 'hide' })
  expect(closes).toEqual([])

  release()
  await clock.settle()
  expect(closes).toEqual(['plugin'])
  expect(panes).toEqual([])
  expect(await barOf(ui)).toBeUndefined()
})

test('no drawing writes state', async ($, on) => {
  const writes = recordWrites(on)
  const { clock, opens, closes } = world(on)
  await start($)
  await clock.settle()
  writes.length = 0

  await draw($, clock, 160)
  const pane = await $.ui.mount(PANE)
  await clock.settle()
  await pane.unmount()
  await draw($, clock, 90)
  const inline = await $.ui.mount(INLINE)
  await clock.settle()
  await inline.unmount()
  await draw($, clock, 100)

  expect([opens.length, closes.length]).toEqual([1, 1])
  expect(writes).toEqual([])
})

// The kit's stand-in for a promise the test lets go of.
const gate = () => {
  let release = () => {}
  const held = new Promise<void>(resolve => {
    release = resolve
  })

  return { held, release: () => release() }
}

test('another surface closes nothing, opens nothing, and is drawn the bar', async ($, on) => {
  const { clock, store, opens, closes, panes } = await docked($, on)

  for (const surface of ['mobile', 'desktop'] as const) {
    // A phone says it docks nothing; a desktop may say it does, at a width of its own.
    const viewport = { columns: 50, rows: 30, isFullscreen: surface === 'desktop' }
    const band = await $.ui.mount({ ...BAND, surface, viewport })
    const pane = await $.ui.mount({ ...INLINE, surface, viewport })
    await clock.settle()

    expect(await barOf(band)).toBe(FRESH)
    expect((await band.findAll({ type: 'Button' })).map(one => one.text)).toEqual(['Hide'])
    expect((await pane.findAll({ type: 'Button' })).map(one => one.text)).toEqual(['Bar', 'Hide'])
    expect((await pane.find({ type: 'Text', text: /ready/ }))?.text).toBe('● ready · sqlite')
    await pane.unmount()
    await band.unmount()
  }
  expect(closes).toEqual([])
  expect(panes).toHaveLength(1)
  expect(opens).toHaveLength(1)

  // The terminal is still docked, and its drawing says so.
  expect(await draw($, clock, 160)).toEqual(NO_BAR)
  expect(opens).toHaveLength(1)

  // Nor does a viewer's drawing follow the choice for the terminal.
  store.set('choice', 'off')
  const band = await $.ui.mount({ ...BAND, surface: 'mobile' })
  await clock.settle()
  expect(await barOf(band)).toBeUndefined()
  expect(closes).toEqual([])
})

test('a wide drawing on another surface opens no pane', async ($, on) => {
  const { clock, opens } = world(on)
  await start($)
  await clock.settle()

  const band = await $.ui.mount({ ...bandAt(200), surface: 'desktop' })
  await clock.settle()

  expect(await barOf(band)).toBe(FRESH)
  expect(opens).toHaveLength(0)
})

test('a command from another client leaves the terminal layout as the terminal drew it', async ($, on) => {
  const { clock, opens } = await docked($, on)
  await command($, 'line', WIDE)
  await clock.settle()
  const viewer = await $.ui.mount({ ...bandAt(50, false), surface: 'mobile' })
  await clock.settle()
  await viewer.unmount()

  const answer = await command($, 'sidebar', { isFullscreen: false, columns: 50 }, 'bridge')
  await clock.settle()

  expect(answer.text).toBe('Showing the sidebar.')
  expect(opens).toHaveLength(2)
})

test('a choice made elsewhere closes the pane, never leaving bar and sidebar together', async ($, on) => {
  const { clock, store, opens, closes, panes } = await docked($, on)

  for (const [word, text] of [['line', FRESH], ['off', undefined]] as const) {
    store.set('choice', word)
    const ui = await $.ui.mount(bandAt(160))
    await clock.settle()
    expect(panes).toEqual([])
    expect(await barOf(ui)).toBe(text)
    await ui.unmount()

    const before = closes.length
    await draw($, clock, 160)
    expect(closes).toHaveLength(before)
    expect(store.get('choice')).toBe(word)

    store.set('choice', 'sidebar')
    expect(await draw($, clock, 160)).toEqual(NO_BAR)
  }
  expect(closes).toEqual(['plugin', 'plugin'])
  expect(opens).toHaveLength(3)

  // A pane that only waits for width goes too.
  panes[0]!.isPlaced = false
  store.set('choice', 'off')
  await draw($, clock, 125)
  expect(panes).toEqual([])
  expect(closes).toHaveLength(3)
})

test('a drawing while the person picks the sidebar closes nothing', async ($, on) => {
  const { clock, opens, closes, panes, surface } = world(on, { stored: { choice: 'line' } })
  panes.push({ id: 'total-recall', title: 'total-recall', isShown: true, isFocused: false, isPlaced: false })
  await start($)
  await clock.settle()
  const write = gate()
  surface.storeHeld = write.held

  // The pick is on its way: the store still reads `line`.
  const picked = command($, 'sidebar', WIDE)
  await clock.settle()
  const ui = await $.ui.mount(bandAt(160))
  await clock.settle()
  expect(closes).toEqual([])

  write.release()
  expect((await picked).text).toBe('Showing the sidebar.')
  await clock.settle()
  expect(closes).toEqual([])
  expect(opens).toHaveLength(1)
  expect(panes).toHaveLength(1)
  expect(await barOf(ui)).toBeUndefined()
})

test('a close asked for by an old drawing is dropped once the sidebar is picked', async ($, on) => {
  const { clock, closes, panes } = world(on, { stored: { choice: 'line' } })
  panes.push({ id: 'total-recall', title: 'total-recall', isShown: true, isFocused: false, isPlaced: false })
  await start($)
  await clock.settle()

  // Drawn under `line`; what it calls for has not run yet.
  const ui = await $.ui.mount(bandAt(160))
  expect(closes).toEqual([])
  expect((await command($, 'sidebar', WIDE)).text).toBe('Showing the sidebar.')
  await clock.settle()

  expect(closes).toEqual([])
  expect(panes).toHaveLength(1)
  expect(await barOf(ui)).toBeUndefined()
})

test('an open answered without a pane is tried once at that width', async ($, on) => {
  const { clock, opens, surface } = world(on)
  await start($)
  await clock.settle()
  surface.isSwallowed = true

  for (let drawing = 0; drawing < 3; drawing++) expect(await draw($, clock, 160)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(1)

  expect(await draw($, clock, 150)).toEqual(WAITING_BAR)
  expect(opens).toHaveLength(2)
})
