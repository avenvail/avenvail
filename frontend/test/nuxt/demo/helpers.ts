import type { Snapshot } from '../../../demo/mock/store'
import { getResponse } from 'msw'
import { demoHandlers } from '../../../demo/mock'
import { DemoStore } from '../../../demo/mock/store'
import seed from '../../../demo/public/demo-seed.json'

export const snapshot = seed as unknown as Snapshot

export function demoStore(storage: Storage | null = null) {
	return new DemoStore(structuredClone(snapshot), storage)
}

/** Sends a request through the demo's handlers, as the service worker would. */
export function demoApi(store: DemoStore) {
	// msw builds its live-updates handler only where EventSource exists.
	globalThis.EventSource ??= class { close() {} } as unknown as typeof EventSource
	const handlers = demoHandlers(store, 'http://localhost')
	return async (method: string, path: string, body?: unknown) => {
		const init: RequestInit = { method, headers: body === undefined ? {} : { 'Content-Type': 'application/json' } }
		if (body !== undefined) init.body = body instanceof FormData ? body : JSON.stringify(body)
		if (body instanceof FormData) init.headers = {}
		const url = /^https?:/.test(path) ? path : `http://localhost${path}`
		const response = await getResponse(handlers, new Request(url, init))
		if (!response) throw new Error(`No demo handler for ${method} ${path}`)
		const json = response.headers.get('Content-Type')?.includes('json')
		const text = json ? await response.text() : ''
		return { status: response.status, headers: response.headers, body: text ? JSON.parse(text) : null }
	}
}

/** Sends a request and returns null when no demo handler answers it, as the service worker would let it through. */
export async function demoResponse(store: DemoStore, url: string) {
	globalThis.EventSource ??= class { close() {} } as unknown as typeof EventSource
	return await getResponse(demoHandlers(store, 'http://localhost'), new Request(url)) ?? null
}

export async function upload(api: ReturnType<typeof demoApi>, file: File) {
	const form = new FormData()
	form.append('file', file)
	return api('POST', '/api/v1/uploads', form)
}

export function fileNamed(store: DemoStore, name: string) {
	const file = store.state.files.find(f => f.detail.name === name)
	if (!file) throw new Error(`No seeded file ${name}`)
	return file
}
