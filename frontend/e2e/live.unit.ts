import { expect, test } from '@playwright/test'
import { IdBatch, LiveConnection, Refresher, type LiveState } from '../app/utils/live'

class FakeSource {
  static all: FakeSource[] = []
  readyState = 0
  onerror: ((event: Event) => void) | null = null
  closed = false
  private listeners = new Map<string, ((event: MessageEvent) => void)[]>()

  constructor(readonly url: string) {
    FakeSource.all.push(this)
  }

  addEventListener(type: string, listener: (event: MessageEvent) => void) {
    this.listeners.set(type, [...this.listeners.get(type) ?? [], listener])
  }

  emit(type: string, data = '{}') {
    if (type === 'ready') this.readyState = 1
    for (const l of this.listeners.get(type) ?? []) l({ data } as MessageEvent)
  }

  fail(permanently: boolean) {
    this.readyState = permanently ? 2 : 0
    this.onerror?.(new Event('error'))
  }

  close() {
    this.closed = true
    this.readyState = 2
  }
}

function harness(canReconnect = async () => true) {
  FakeSource.all = []
  const states: LiveState[] = []
  const timers: { fn: () => void, ms: number }[] = []
  const connection = new LiveConnection({
    url: '/api/v1/events',
    createSource: url => new FakeSource(url),
    canReconnect,
    onState: s => states.push(s),
    random: () => 1,
    setTimer: (fn, ms) => {
      const timer = { fn, ms }
      timers.push(timer)
      return timer
    },
    clearTimer: (t) => { timers.splice(timers.indexOf(t as never), 1) },
  })
  return { connection, states, timers, source: () => FakeSource.all.at(-1)! }
}

const flush = () => new Promise(r => setTimeout(r, 0))

test('opens one connection and resyncs on every ready', () => {
  const { connection, states, source } = harness()
  let resyncs = 0
  connection.onResync(() => resyncs++)
  connection.start()
  connection.start()
  expect(FakeSource.all).toHaveLength(1)
  source().emit('ready')
  expect(connection.state).toBe('open')
  source().fail(false)
  expect(connection.state).toBe('connecting')
  source().emit('ready')
  source().emit('resync')
  expect(resyncs).toBe(3)
  expect(FakeSource.all).toHaveLength(1)
  expect(states).toEqual(['connecting', 'open', 'connecting', 'open'])
})

test('delivers changes to handlers until they unsubscribe, and ignores unknown or malformed events', () => {
  const { connection, source } = harness()
  const seen: unknown[] = []
  const off = connection.on('files.changed', c => seen.push(c))
  connection.on('files.changed', () => { throw new Error('a broken handler') })
  connection.start()
  source().emit('ready')
  source().emit('files.changed', '{"fileIds":["a"],"later":true}')
  source().emit('files.changed', 'not json')
  source().emit('something.new', '{}')
  off()
  source().emit('files.changed', '{"fileIds":["b"]}')
  expect(seen).toEqual([{ fileIds: ['a'], later: true }, {}])
  expect(connection.listeners).toBe(1)
})

test('backs off after a refused connection and stops once signed out', async () => {
  let signedIn = true
  const { connection, timers, source } = harness(async () => signedIn)
  connection.start()
  source().fail(true)
  expect(connection.state).toBe('retrying')
  expect(timers.map(t => t.ms)).toEqual([5000])
  timers.shift()!.fn()
  await flush()
  expect(FakeSource.all).toHaveLength(2)
  source().fail(true)
  expect(timers.map(t => t.ms)).toEqual([10_000])
  signedIn = false
  timers.shift()!.fn()
  await flush()
  expect(connection.state).toBe('stopped')
  expect(FakeSource.all).toHaveLength(2)
})

test('a ready resets the backoff and stop cancels a pending retry', async () => {
  const { connection, timers, source } = harness()
  connection.start()
  source().fail(true)
  timers.shift()!.fn()
  await flush()
  source().emit('ready')
  source().fail(true)
  expect(timers.map(t => t.ms)).toEqual([5000])
  connection.stop()
  expect(timers).toHaveLength(0)
  expect(source().closed).toBe(true)
  connection.start()
  expect(FakeSource.all).toHaveLength(3)
})

test('a closed connection ignores events from its old source', () => {
  const { connection, source } = harness()
  let changes = 0
  connection.on('files.changed', () => changes++)
  connection.start()
  const old = source()
  connection.stop()
  old.emit('files.changed', '{}')
  expect(changes).toBe(0)
})

test('the refresher never overlaps runs and follows up once when asked during a run', async () => {
  let running = 0
  let most = 0
  let runs = 0
  let release: () => void = () => {}
  const refresher = new Refresher(async () => {
    runs++
    running++
    most = Math.max(most, running)
    await new Promise<void>(r => { release = r })
    running--
  })
  refresher.request()
  refresher.request()
  refresher.request()
  expect(runs).toBe(1)
  release()
  await flush()
  expect(runs).toBe(2)
  release()
  await refresher.idle()
  expect(runs).toBe(2)
  expect(most).toBe(1)
})

test('canceling aborts the run in flight so its result can be dropped', async () => {
  let signal: AbortSignal | undefined
  let release: () => void = () => {}
  const refresher = new Refresher(async (s) => {
    signal = s
    await new Promise<void>(r => { release = r })
  })
  refresher.request()
  refresher.cancel()
  expect(signal?.aborted).toBe(true)
  release()
  await refresher.idle()
  refresher.request()
  expect(signal?.aborted).toBe(false)
  release()
  await refresher.idle()
})

test('the refresher coalesces requests within its delay', async () => {
  let runs = 0
  const refresher = new Refresher(async () => { runs++ }, 20)
  refresher.request()
  refresher.request()
  await refresher.idle()
  expect(runs).toBe(1)
})

test('id batches dedupe and fall back to everything past the limit', () => {
  const batch = new IdBatch()
  batch.add(['a', 'b'])
  batch.add(['b'])
  expect(batch.take(10)).toEqual({ all: false, ids: ['a', 'b'] })
  batch.add(['a', 'b', 'c'])
  expect(batch.take(2)).toEqual({ all: true, ids: [] })
  batch.markAll()
  expect(batch.take(10)).toEqual({ all: true, ids: [] })
  expect(batch.take(10)).toEqual({ all: false, ids: [] })
})
