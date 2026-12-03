/** Experimental: hints that something changed. Payloads carry ids only; refetch through the API. */
export interface LiveChange {
  fileIds?: string[]
  folderIds?: string[]
  runIds?: string[]
  workflowIds?: string[]
  importRunIds?: string[]
  reasons?: string[]
}

export type LiveEvent = 'files.changed' | 'files.removed' | 'folders.changed' | 'runs.changed' | 'quarantine.changed'
  | 'imports.changed' | 'tags.changed' | 'fields.changed' | 'workflows.changed'

export type LiveState = 'idle' | 'connecting' | 'open' | 'retrying' | 'stopped'

interface SourceLike {
  readonly readyState: number
  addEventListener(type: string, listener: (event: MessageEvent) => void): void
  close(): void
  onerror: ((event: Event) => void) | null
}

export interface LiveOptions {
  url: string
  createSource: (url: string) => SourceLike
  /** Asked before reconnecting after the browser gave up; false stops for good (signed out). */
  canReconnect: () => Promise<boolean>
  onState?: (state: LiveState) => void
  random?: () => number
  setTimer?: (fn: () => void, ms: number) => unknown
  clearTimer?: (handle: unknown) => void
}

const events: LiveEvent[] = ['files.changed', 'files.removed', 'folders.changed', 'runs.changed', 'quarantine.changed',
  'imports.changed', 'tags.changed', 'fields.changed', 'workflows.changed']
const closed = 2
const firstRetry = 5_000
const maxRetry = 5 * 60_000

/**
 * One EventSource for the tab. The browser reconnects on its own after a dropped connection; this only steps in
 * once it gives up (the server refused), retrying with backoff and jitter while the session is still valid.
 */
export class LiveConnection {
  private source: SourceLike | null = null
  private timer: unknown = null
  private attempts = 0
  private readonly handlers = new Map<string, Set<(change: LiveChange) => void>>()
  private readonly resyncs = new Set<() => void>()
  state: LiveState = 'idle'

  constructor(private readonly options: LiveOptions) {}

  start() {
    if (this.state !== 'idle' && this.state !== 'stopped') return
    this.connect()
  }

  stop() {
    this.clearRetry()
    this.source?.close()
    this.source = null
    this.attempts = 0
    this.setState('stopped')
  }

  on(event: LiveEvent, handler: (change: LiveChange) => void) {
    let set = this.handlers.get(event)
    if (!set) this.handlers.set(event, set = new Set())
    set.add(handler)
    return () => { set.delete(handler) }
  }

  /** Called on every (re)connect and on a resync: anything may have changed, so refetch what is shown. */
  onResync(handler: () => void) {
    this.resyncs.add(handler)
    return () => { this.resyncs.delete(handler) }
  }

  resync() {
    for (const handler of [...this.resyncs]) safely(handler)
  }

  get listeners() {
    let count = this.resyncs.size
    for (const set of this.handlers.values()) count += set.size
    return count
  }

  private connect() {
    this.clearRetry()
    this.setState('connecting')
    let source: SourceLike
    try {
      source = this.options.createSource(this.options.url)
    }
    catch {
      this.scheduleRetry()
      return
    }
    this.source = source
    source.addEventListener('ready', () => {
      if (this.source !== source) return
      this.attempts = 0
      this.setState('open')
      this.resync()
    })
    source.addEventListener('resync', () => {
      if (this.source === source) this.resync()
    })
    for (const event of events) {
      source.addEventListener(event, (e) => {
        if (this.source !== source) return
        const change = parse(e.data)
        for (const handler of [...this.handlers.get(event) ?? []]) safely(() => handler(change))
      })
    }
    source.onerror = () => {
      if (this.source !== source) return
      if (source.readyState === closed) {
        source.close()
        this.source = null
        this.scheduleRetry()
      }
      else {
        this.setState('connecting')
      }
    }
  }

  private scheduleRetry() {
    this.setState('retrying')
    const base = Math.min(firstRetry * 2 ** this.attempts, maxRetry)
    this.attempts++
    const delay = base * (0.5 + (this.options.random ?? Math.random)() * 0.5)
    const set = this.options.setTimer ?? ((fn, ms) => setTimeout(fn, ms))
    this.timer = set(async () => {
      this.timer = null
      if (this.state !== 'retrying') return
      let ok = false
      try {
        ok = await this.options.canReconnect()
      }
      catch { /* treated as a failed attempt */ }
      if (this.state !== 'retrying') return
      if (ok) this.connect()
      else this.stop()
    }, delay)
  }

  private clearRetry() {
    if (this.timer === null) return
    ;(this.options.clearTimer ?? (h => clearTimeout(h as ReturnType<typeof setTimeout>)))(this.timer)
    this.timer = null
  }

  private setState(state: LiveState) {
    if (this.state === state) return
    this.state = state
    this.options.onState?.(state)
  }
}

function parse(data: unknown): LiveChange {
  try {
    const value = JSON.parse(String(data))
    return value && typeof value === 'object' ? value as LiveChange : {}
  }
  catch {
    return {}
  }
}

function safely(fn: () => void) {
  try {
    fn()
  }
  catch (e) {
    console.error(e)
  }
}

/**
 * Runs a refresh at most once at a time. Requests while one runs mark it dirty, and one more run follows. Each run
 * gets a signal that aborts when the refresh is canceled (the view changed), so stale responses are dropped.
 */
export class Refresher {
  private running: Promise<void> | null = null
  private dirty = false
  private controller: AbortController | null = null
  private timer: ReturnType<typeof setTimeout> | null = null

  constructor(private readonly run: (signal: AbortSignal) => Promise<void>, private readonly delay = 0) {}

  request() {
    if (this.running) {
      this.dirty = true
      return
    }
    if (this.timer) return
    if (this.delay <= 0) {
      this.start()
      return
    }
    this.timer = setTimeout(() => {
      this.timer = null
      this.start()
    }, this.delay)
  }

  cancel() {
    this.dirty = false
    if (this.timer) clearTimeout(this.timer)
    this.timer = null
    this.controller?.abort()
  }

  get busy() {
    return !!this.running || !!this.timer
  }

  /** Resolves once no run is in flight or pending. */
  async idle() {
    while (this.running || this.timer) {
      if (this.running) await this.running
      else await new Promise(r => setTimeout(r, 5))
    }
  }

  private start() {
    const controller = this.controller = new AbortController()
    this.dirty = false
    this.running = (async () => {
      try {
        await this.run(controller.signal)
      }
      catch { /* the next request or the fallback poll tries again */ }
    })().finally(() => {
      this.running = null
      if (this.dirty) {
        this.dirty = false
        this.start()
      }
    })
  }
}

/** Ids waiting for a refresh, taken in one batch. */
export class IdBatch {
  private ids = new Set<string>()
  private all = false

  add(ids: Iterable<string> | undefined) {
    for (const id of ids ?? []) this.ids.add(id)
  }

  /** Everything is stale: the next refresh reloads instead of looking up ids. */
  markAll() {
    this.all = true
  }

  take(limit: number): { all: boolean, ids: string[] } {
    const all = this.all || this.ids.size > limit
    const ids = all ? [] : [...this.ids]
    this.ids.clear()
    this.all = false
    return { all, ids }
  }

  get size() {
    return this.all ? Infinity : this.ids.size
  }
}
