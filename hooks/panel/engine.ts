// hooks/panel/engine.ts — finds the plugin's engine, for register.tsx and now.ts.
import type { EngineInterface } from 'claude-code'

// This plugin's provisioned engine, found by hooks/engine-path.js, and no other. It is run by
// argument vector, so a path with spaces stays whole. Rejects when the lookup cannot run or finish.
export async function findEngine($: EngineInterface) {
  // From the plugin's directory: a bare `node` must not be found in the project's.
  const found = await $.process.run(['node', `${$.plugin.root}/hooks/engine-path.js`], {
    cwd: $.plugin.root,
  })
  if (found.exitCode !== 0) return { state: 'failed' as const, path: '' }

  const path = found.stdout.trim()

  return path === '' ? { state: 'missing' as const, path } : { state: 'ready' as const, path }
}
