import type { HttpHandler } from 'msw'
import type { Snapshot } from './store'
import { http, HttpResponse, sse } from 'msw'
import { accountHandlers } from './account'
import { clearBlobs, keepOnly, startBlobSession } from './blobs'
import { connectionHandlers } from './connections'
import { origin, scopeHandlersTo } from './http'
import { libraryHandlers, resumeProcessing } from './library'
import { sharingHandlers } from './sharing'
import { detectedTimeZone } from '~/utils/timeZones'
import { transcriptHandlers } from './transcripts'
import { DemoStore, withOrigin } from './store'
import { backfill, workflowHandlers } from './workflows'

export const resetPath = '/__demo/reset'

/** Live updates: the stream the dashboard listens to, fed by the store instead of a server. */
function liveHandler(store: DemoStore): HttpHandler {
	return sse(`${origin()}/api/v1/events`, ({ client }) => {
		client.send({ event: 'ready', data: '{}' } as never)
		const stop = store.subscribe((event, change) => {
			try {
				client.send({ event, data: JSON.stringify(change) } as never)
			}
			catch {
				stop()
			}
		})
	})
}

export function demoHandlers(store: DemoStore, at = location.origin): HttpHandler[] {
	scopeHandlersTo(at)
	return [
		http.post(`${at}${resetPath}`, async () => {
			store.reset()
			await clearBlobs()
			await backfill(store)
			return new HttpResponse(null, { status: 204 })
		}),
		liveHandler(store),
		...libraryHandlers(store),
		...sharingHandlers(store),
		...workflowHandlers(store),
		...connectionHandlers(store),
		...transcriptHandlers(store),
		// Last: answers every other API route with "not available in the demo".
		...accountHandlers(store),
	]
}

export async function createStore(storage: Storage | null) {
	const res = await fetch('/demo-seed.json')
	const snapshot = withOrigin(await res.json() as Snapshot, location.origin)
	// As if the visitor had picked their detected zone at setup.
	snapshot.me.timeZone ??= detectedTimeZone(['UTC', ...Intl.supportedValuesOf('timeZone')])
	const store = new DemoStore(snapshot, storage)
	// Runs step through in the tab, so a reload stops any that were still going.
	for (const run of store.state.runs) {
		if (['queued', 'running', 'retrying', 'waiting'].includes(run.run.state)) {
			Object.assign(run.run, { state: 'canceled', completedAt: store.now(), errorMessage: 'The page reloaded while this run was going.' })
		}
	}
	// Every upload is one request: the demo has no resumable sessions.
	store.state.instance.uploadChunkBytes = 0
	store.state.instance.maxUploadBytes = 25 * 1024 * 1024
	const uploads = () => store.state.files.flatMap(f => 'blob' in f.content ? [f.content.blob] : [])
	await startBlobSession(storage, uploads)
	await keepOnly(uploads())
	void resumeProcessing(store)
	if (store.fresh) await backfill(store)
	return store
}
