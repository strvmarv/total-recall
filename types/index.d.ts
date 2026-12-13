// What the panel mod (hooks/panel/register.tsx) keeps in `$.state`.

export type PanelCounts = { searches: number; used: number; stored: number }

/** The last answer from the engine, and when it came (milliseconds). */
export type PanelEngine = {
  state: 'ready' | 'missing' | 'failed'
  status: {
    storage: string | null
    pins: { count: number; tokens: number } | null
    memory: { hot: number; warm: number; cold: number } | null
    knowledge: { collections: number; chunks: number } | null
  } | null
  /** The session's project root asked about; absent in a value an earlier version stored. */
  dir?: string
  at: number
}

export type PanelChoice = 'sidebar' | 'line' | 'off'

declare module 'claude-code' {
  interface PluginState {
    'total-recall': { counts: PanelCounts; engine: PanelEngine | null; choice: PanelChoice | null }
  }
}
