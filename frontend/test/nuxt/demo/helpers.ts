import type { Snapshot } from '../../../demo/mock/store'
import { getResponse } from 'msw'
import { demoHandlers } from '../../../demo/mock'
import { DemoStore } from '../../../demo/mock/store'
import seed from '../../../demo/public/demo-seed.json'

export const snapshot = seed as unknown as Snapshot

export function demoStore() {
	return new DemoStore(structuredClone(snapshot), null)
}

/** Sends a request through the demo's handlers, as the service worker would. */
export function demoApi(store: DemoStore) {
	// msw builds its live-updates handler only where EventSource exists.
	globalThis.EventSource ??= class { close() {} } as unknown as typeof EventSource
	const handlers = demoHandlers(store)
	return async (method: string, path: string, body?: unknown) => {
		const init: RequestInit = { method, headers: body === undefined ? {} : { 'Content-Type': 'application/json' } }
		if (body !== undefined) init.body = body instanceof FormData ? body : JSON.stringify(body)
		if (body instanceof FormData) init.headers = {}
		const response = await getResponse(handlers, new Request(`http://localhost${path}`, init))
		if (!response) throw new Error(`No demo handler for ${method} ${path}`)
		const text = await response.text()
		return { status: response.status, body: text ? JSON.parse(text) : null }
	}
}

export function fileNamed(store: DemoStore, name: string) {
	const file = store.state.files.find(f => f.detail.name === name)
	if (!file) throw new Error(`No seeded file ${name}`)
	return file
}
