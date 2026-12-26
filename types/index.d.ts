// What the panel mod (hooks/panel/register.tsx) keeps in `$.state`.

export type PanelCounts = { searches: number; used: number; stored: number }

/** Tokens in and out of one window; null where nothing counted the figure. */
export type PanelTokens = { in: number | null; out: number | null }

/**
 * Git sync on this machine: stopped (it had joined), or joined. A null time or count is unknown.
 * `lastSuccess` is in milliseconds, and null when sync never succeeded.
 */
export type PanelSync =
  | { joined: false }
  | {
    joined: true
    lastSuccess: number | null
    lastError: boolean
    /** The background sync's interval; 0 when it is off. */
    intervalSeconds: number
    /** Items waiting for the person's review. */
    review: number | null
    /** Memories held back from sync. */
    blocked: number | null
  }

/** The last answer from the engine, and when it came (milliseconds). */
export type PanelEngine = {
  state: 'ready' | 'missing' | 'failed'
  status: {
    storage: string | null
    pins: { count: number; tokens: number } | null
    memory: { hot: number; warm: number; cold: number } | null
    /** Whether the stored memory embeddings were made by another embedder than the configured one. */
    reembed: boolean | null
    /** The newer version waiting. */
    update: string | null
    /** Token usage since local midnight, and over 7 and 30 days. */
    tokens: {
      today: PanelTokens
      week: PanelTokens
      month: PanelTokens
      /** When usage was last counted (milliseconds), or null when never. */
      countedAt: number | null
    } | null
    /** Null outside git mode and where no repository was joined; absent in a value an earlier version stored. */
    sync: PanelSync | null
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

/** One row of the ISSUES or PRS section. The mod builds the address itself; it is never taken from GitHub's answer. */
export type PanelIssue = { number: number; label: string; href: string }

/**
 * The last read of the open issues (or, in the `pulls` value, the open pull requests: the same shape,
 * read the same way, under its own clock) of the repository of `dir`, and when it ended (milliseconds).
 * `issues` is null for a read that gave nothing: no GitHub remote, none open, a failure or an
 * answer that could not be read. `more` is the rest of the open ones beyond those listed, when GitHub
 * says there are some; a list stored by an earlier version of the mod has none. The next read is
 * `ISSUES_EVERY` after `at`, whatever came of this one.
 */
export type PanelIssues = { dir: string; issues: PanelIssue[] | null; more?: PanelMore | null; at: number }

/** The open issues (or pull requests) beyond the listed ones: how many, and the address of the repository's issues (or pulls) page, built by the mod. */
export type PanelMore = { count: number; href: string }

/**
 * An agent of the session as the panel last knew it. `endedAs` is what its last turn end said, and
 * `isInferred` that `status` was worked out from its absence from the agent list.
 */
export type PanelAgent = {
  id: string
  parentId: string | null
  description: string
  type: string
  status: string
  /** `startTime` from the agent list, 0 where it gave none. */
  startedAt: number
  isHidden: boolean
  endedAs: string | null
  isInferred: boolean
}

/** What the RUNNING section is drawn from: the agents seen, and the background tasks of the last stop. */
export type PanelRunning = {
  agents: PanelAgent[]
  /** `startedAt` is when the panel first saw the task. */
  background: { id: string; type: string; description: string; status: string; startedAt: number }[]
}

export type PanelChoice = 'sidebar' | 'line' | 'off'

export type PanelTask = { id: string; subject: string; status: 'pending' | 'in_progress' | 'completed' }

/** One memory or knowledge entry in a list of the Memory view. */
export type PanelRow = { id: string; type: 'memory' | 'knowledge' | 'session'; project: string | null; preview: string; isRemote: boolean }

/** At most 20 rows, newest first, and the ids of the ones pushed out (rows and older together at most 200). */
export type PanelRows = { rows: PanelRow[]; older: string[] }

/** Null in `PanelNow` until it was read. `ids` holds every pin read, at most 200; `rows` the first 20. */
export type PanelPins =
  | { state: 'ready'; rows: PanelRow[]; ids: string[] }
  | { state: 'failed' | 'unavailable' }

/** `recall` is null until the eval report was read. */
export type PanelNow = {
  view: 'overview' | 'now' | 'search' | 'stats' | 'sync'
  recalled: PanelRows
  stored: PanelRows
  pins: PanelPins | null
  recall: PanelRecall | null
  health: PanelHealth | null
}

/** What `panel stats` printed. A figure the engine could not read is null. */
export type PanelHealth =
  | {
      state: 'ready'
      databaseBytes: number | null
      folderBytes: number | null
      warm: { total: number; neverRecalled: number } | null
      days: { stored: number; searched: number }[] | null
    }
  | { state: 'failed' | 'unavailable' }

/** The last 7 days' recall figures: the scored searches and the share whose results were used (0 to 1). */
export type PanelRecall =
  | { state: 'ready'; scored: number; hitRate: number }
  | { state: 'failed' | 'unavailable' }

/**
 * The near-duplicate scan, null until it was asked for. `at` is when the result came (milliseconds),
 * `scanned` of `scannable` hot and warm memories were checked, and `found` is how many groups there were
 * before any was forgotten. A state value of its own: with `now`
 * it would be too large for one.
 */
export type PanelDups =
  | { state: 'scanning' }
  | { state: 'ready'; at: number; scanned: number; scannable: number; found: number; groups: PanelRow[][] }
  | { state: 'failed' | 'unavailable' }

/** What the Search view can search: memories, knowledge, or past sessions. */
export type SearchKind = 'memory' | 'knowledge' | 'session'

/** A search result's row; `note` is the dim line under it. */
export type PanelResult = PanelRow & { note: string }

/**
 * The Search view's last search. `notice` is the engine's own line, in state 'message'. `older` holds
 * the ids of results forgotten or deleted since. A state value of its own, as `dups` is.
 */
export type PanelSearch = {
  kind: SearchKind
  query: string
  state: 'idle' | 'searching' | 'ready' | 'failed' | 'unavailable' | 'message'
  notice: string | null
  rows: PanelResult[]
  older: string[]
}

export type ListKey = 'recalled' | 'stored' | 'pinned' | 'duplicates' | 'results'

/** The open row. `notice` is a line under its text or, in state 'message', in the text's place. */
export type OpenRow = {
  list: ListKey
  id: string
  state: 'reading' | 'shown' | 'message'
  type: 'memory' | 'knowledge' | 'session'
  project: string | null
  text: string
  notice: string | null
  isConfirming: boolean
}

/** What the Stats view draws; a null section is left out, and a null `recall` is not read yet. */
export type StatsModel = {
  storage: string[]
  activity: string[] | null
  payoff: string[]
  dups: {
    button: boolean
    notices: string[]
    groups: {
      rows: {
        key: string
        id: string
        label: string
        project: null
        open: {
          meta: string
          text: string | null
          notice: string | null
          buttons: ('forget' | 'confirm')[]
          confirm: { warning: string | null; button: string }
        } | null
        isPinned: boolean
      }[]
      /** How many of the group are not drawn. */
      more: string | null
    }[]
    /** How many groups are not drawn. */
    more: string | null
  }
}

/** Git sync as `panel sync` told it. A null is unknown, or not configured. */
export type PanelSyncGit =
  | { state: 'notSetUp' }
  | { state: 'notJoined'; remote: string | null; branch: string | null }
  | { state: 'broken'; reason: string | null }
  | { state: 'unavailable'; storage: string }
  | {
      state: 'joined'
      remote: string | null
      branch: string | null
      lastSuccess: number | null
      lastError: boolean
      waiting: number | null
      blocked: number | null
    }

/** The transcript archive as `panel sync` told it. */
export type PanelSyncArchive =
  | { enabled: boolean; supported: false }
  | {
      enabled: boolean
      supported: true
      counts: { sessions: number | null; chunks: number | null; waiting: number | null; failed: number | null } | null
      /** Why there are no counts. */
      uncounted: 'absent' | 'upgrade' | 'unreadable' | null
      embedder: { ready: boolean; reason: string | null } | null
      /** Null with no run yet; absent for one that could not be read. */
      lastRun?: { at: number; embedded: number | null; how: string | null } | null
      /** Whether an embed run holds the archive's lease; null when it could not be read. */
      running: boolean | null
    }

/** The last `panel sync` read; a null section could not be read. `unavailable`: the engine lacks the command. */
export type PanelSyncRead =
  | { state: 'ready'; git: PanelSyncGit | null; archive: PanelSyncArchive | null }
  | { state: 'failed' | 'unavailable' }

/**
 * The Sync view's last read, how the panel's last sync ended, and its last setup run: `running` while
 * a join, start or leave is out, `lines` what it said once it ended, `isRefused` when it did not work.
 */
export type PanelSyncTab = {
  read: PanelSyncRead | null
  ending: string | null
  /** Absent in a value an earlier version stored. */
  setup?: { running: 'joining' | 'starting' | 'leaving' | null; lines: string[]; isRefused?: boolean } | null
  /** A failed Turn off; `enabled` is the archive's in the first read after it. */
  offFailed: { enabled?: boolean } | null
}

export type PanelArchiveKind = 'backfill' | 'embed'

/** A line of `transcripts backfill|embed --progress json`; a null count could not be read. */
export type PanelArchiveProgress =
  | { type: 'sessions'; host: string | null; done: number | null; total: number | null }
  | { type: 'embed'; embedded: number | null; total: number | null; remaining: number | null }

/** The archive job that is out. */
export type PanelArchiveJob = { kind: PanelArchiveKind; progress: PanelArchiveProgress | null }

/** Says that a job is out, over a reload, which ends the job. */
export type PanelArchiveMarker = { kind: PanelArchiveKind }

/** How the panel's last archive job ended, and what Turn off waits for or came to. */
export type PanelArchiveDrawn = { ending: string | null; isConfirmingOff: boolean }

/** What the Sync view draws of the archive's upkeep. */
export type PanelArchiveRun = PanelArchiveDrawn & { job: PanelArchiveJob | null }

/** A row of `panel review --json`: a review item, or a memory held back (`kind` `held-back`). */
export type PanelReviewRow = {
  kind: string
  id: string
  state: string | null
  direction: string | null
  arrivedAt: number | null
  reason: string | null
  /** Null for a memory that is gone or cannot be read; empty for a text with no line. */
  preview: string | null
}

export type PanelReviewList = { state: 'ready'; items: PanelReviewRow[] } | { state: 'failed' }

/** One text of a review item; `loser` is set only for a loser. */
export type PanelReviewText = {
  source: string
  loser: number | null
  side: string | null
  machine: string | null
  stamp: string | null
  text: string | null
}

export type PanelReview = {
  kind: string
  state: string
  direction: string | null
  cause: string | null
  /** The shown hash an answer carries; null for a deletion held from another machine. */
  hash: string | null
  machine: string | null
  project: string | null
  scope: string | null
  unreadable: boolean
  tooLong: boolean
  texts: PanelReviewText[]
}

export type PanelHeldBack = {
  reason: string
  state: 'shown' | 'not-shown' | 'gone' | 'unreadable'
  text: string | null
  tags: string[]
  project: string | null
  scope: string | null
  hash: string | null
}

/** `panel review show <id> --json`. */
export type PanelReviewItem =
  | { state: 'ready'; reviews: PanelReview[]; heldBack: PanelHeldBack | null }
  | { state: 'failed' }

/** The page of each section shown, from 0. */
export type PanelReviewPages = { waiting: number; held: number }

/** The open row. `item` is null until it is read. */
export type PanelReviewOpen = {
  key: string
  item: PanelReviewItem | null
  /** The action pressed once that waits for its second press. */
  confirming: string | null
  isWorking: boolean
  /** Another row's answer is out. */
  isOtherOut?: boolean
  /** A refusal's text, or `the answer may not have happened`. */
  notice: string | null
}

/** What `$.state` keeps of the review rows: the page of each section and the open row's key. */
export type PanelReviewState = { pages: PanelReviewPages; openKey: string | null }

/** What the usage bars are drawn from; `context` is null between a /clear and the next measurement. */
export type PanelUsage = {
  context: { window: number; tokens?: number; percent?: number } | null
  rateLimits: { kind: string; percentUsed: number; resetsAt?: string }[]
}

declare module 'claude-code' {
  interface PluginState {
    'total-recall': {
      counts: PanelCounts
      engine: PanelEngine | null
      choice: PanelChoice | null
      tasks: PanelTask[]
      server: PanelServer | null
      issues: PanelIssues | null
      pulls: PanelIssues | null
      now: PanelNow
      dups: PanelDups | null
      search: PanelSearch
      syncTab: PanelSyncTab
      archiveRun: PanelArchiveDrawn
      archiveMarker: PanelArchiveMarker | null
      review: PanelReviewState
      usage: PanelUsage | null
      running: PanelRunning | null
    }
  }
}
