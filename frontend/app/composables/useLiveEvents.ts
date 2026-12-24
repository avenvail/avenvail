import * as Api from '~/api/generated'
import { withAccount } from '~/api/client'

let connection: LiveConnection | null = null
const state = ref<LiveState>('idle')

/** The tab's one live connection, created on first use in the browser. */
export function liveConnection() {
	if (!import.meta.client) return null
	connection ??= new LiveConnection({
		url: '/api/v1/events',
		createSource: url => new EventSource(withAccount(url), { withCredentials: false }),
		canReconnect: async () => {
			try {
				await Api.getMe()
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

/** Calls `refresh` every `interval` while `active()` holds and the tab is visible, and once whenever it becomes visible again. */
export function useVisiblePoll(refresh: () => unknown, interval: number, active: () => boolean = () => true) {
	let timer: ReturnType<typeof setInterval> | undefined
	const visible = ref(import.meta.client ? document.visibilityState === 'visible' : false)
	const polling = computed(() => visible.value && active())

	function onVisibility() {
		visible.value = document.visibilityState === 'visible'
		if (visible.value && active()) refresh()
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

/** The current time, kept fresh while the tab is visible, for times shown relative to now. */
export function useNow(interval = 15_000) {
	const now = ref(Date.now())
	useVisiblePoll(() => { now.value = Date.now() }, interval)
	return readonly(now)
}

/** Polls while the live connection is down, for data its events already cover. */
export function useFallbackPoll(refresh: () => unknown, interval: number, active: () => boolean = () => true) {
	const { connected } = useLiveEvents()
	return useVisiblePoll(refresh, interval, () => !connected.value && active())
}

interface LiveRefreshOptions {
	events: LiveEvent[]
	/** Only changes this returns true for refresh; every change otherwise. */
	matches?: (change: LiveChange) => boolean
	/** While false, nothing refreshes. */
	active?: () => boolean
	/** While the stream is down, refresh this often (ms) as long as `polling()` holds. */
	fallback: number
	polling?: () => boolean
}

/**
 * Reloads a page's data when the stream says it changed, after reconnects, and on a fallback timer while it's down.
 * `cancel` aborts a reload in flight, so a slow one for data that is no longer shown doesn't hold up the next.
 */
export function useLiveRefresh(load: (signal: AbortSignal) => Promise<unknown>, o: LiveRefreshOptions) {
	const { on, onResync } = useLiveEvents()
	const active = o.active ?? (() => true)
	const refresher = new Refresher(async (signal) => { await load(signal) }, 150)
	for (const event of o.events) {
		on(event, (change) => {
			if (active() && (o.matches?.(change) ?? true)) refresher.request()
		})
	}
	onResync(() => { if (active()) refresher.request() })
	useFallbackPoll(() => refresher.request(), o.fallback, () => active() && (o.polling?.() ?? true))
	onScopeDispose(() => refresher.cancel())
	return { refresh: () => refresher.request(), cancel: () => refresher.cancel() }
}
