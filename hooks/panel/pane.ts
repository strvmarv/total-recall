// hooks/panel/pane.ts — the sidebar's pane, and the debug log: what register.tsx and now.ts both use.
import type { EngineInterface } from 'claude-code'

// The sidebar's pane.
export const PANE = 'total-recall'

export function logError($: EngineInterface, error: unknown) {
  $.ui.log(`total-recall panel: ${(error as Error)?.name ?? 'Error'}`, { to: 'debug' })
}

export async function ourPane($: EngineInterface) {
  return (await $.ui.panes()).find(pane => pane.id === PANE)
}

// The engine's own record, so it holds after /clear and a reload. A sidebar behind another pane's
// tab is placed, so it counts.
export async function isDocked($: EngineInterface) {
  return (await ourPane($))?.isPlaced === true
}
