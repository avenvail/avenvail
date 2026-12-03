let connection: LiveConnection | null = null
const state = ref<LiveState>('idle')

/** The tab's one live connection, created on first use in the browser. */
export function liveConnection() {
  if (!import.meta.client) return null
  connection ??= new LiveConnection({
    url: '/api/v1/events',
    createSource: url => new EventSource(url, { withCredentials: false }),
    canReconnect: async () => {
      try {
        await api('/api/v1/auth/me')
        return true
      }
      catch (e) {
        const status = (e as { statusCode?: number }).statusCode
        return status !== 401 && status !== 403
      }
    },
    onState: (s) => { state.value = s },
  })
  return connection
}

if (import.meta.hot) {
  import.meta.hot.dispose(() => {
    connection?.stop()
    connection = null
  })
}

/**
 * Live invalidation hints for the signed-in tab. Handlers are removed with the calling component; `connected` is
 * false whenever polling should cover for the stream.
 */
export function useLiveEvents() {
  const live = liveConnection()

  function keep(off: () => void) {
    if (getCurrentScope()) onScopeDispose(off)
    return off
  }

  return {
    connected: computed(() => state.value === 'open'),
    state: readonly(state),
    on: (event: LiveEvent, handler: (change: LiveChange) => void) => keep(live?.on(event, handler) ?? (() => {})),
    onResync: (handler: () => void) => keep(live?.onResync(handler) ?? (() => {})),
  }
}

/**
 * Calls `refresh` every `interval` while `active()` and the live stream is down, never while the tab is hidden, and
 * once whenever the tab becomes visible again.
 */
export function useFallbackPoll(refresh: () => unknown, interval: number, active: () => boolean = () => true) {
  const { connected } = useLiveEvents()
  let timer: ReturnType<typeof setInterval> | undefined
  const visible = ref(import.meta.client ? document.visibilityState === 'visible' : false)
  const polling = computed(() => !connected.value && visible.value && active())

  function onVisibility() {
    visible.value = document.visibilityState === 'visible'
    if (visible.value && !connected.value && active()) refresh()
  }

  watch(polling, (on) => {
    clearInterval(timer)
    timer = on ? setInterval(() => refresh(), interval) : undefined
  }, { immediate: true })

  if (import.meta.client) {
    document.addEventListener('visibilitychange', onVisibility)
    onScopeDispose(() => {
      clearInterval(timer)
      document.removeEventListener('visibilitychange', onVisibility)
    })
  }
  return { polling }
}
