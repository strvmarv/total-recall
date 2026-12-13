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
    /** Whether the stored memory embeddings were made by another embedder than the configured one. */
    reembed: boolean | null
    /** The newer version waiting. */
    update: string | null
  } | null
  /** The session's project root asked about; absent in a value an earlier version stored. */
  dir?: string
  at: number
}

/** What a `session_start` result said of the server. */
export type PanelServer = {
  storage: string | null
  isFallback: boolean
  isRetrievalDropped: boolean
  isSelfTestFailed: boolean
}

export type PanelChoice = 'sidebar' | 'line' | 'off'

export type PanelTask = { id: string; subject: string; status: 'pending' | 'in_progress' | 'completed' }

declare module 'claude-code' {
  interface PluginState {
    'total-recall': {
      counts: PanelCounts
      engine: PanelEngine | null
      choice: PanelChoice | null
      tasks: PanelTask[]
      server: PanelServer | null
    }
  }
}
