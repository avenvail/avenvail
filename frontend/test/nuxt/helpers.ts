import { mountSuspended } from '@nuxt/test-utils/runtime'
import { defineComponent } from 'vue'

/** Runs a composable inside a mounted component, so lifecycle hooks and injections work. */
export async function withSetup<T>(composable: () => T) {
	let result!: T
	const wrapper = await mountSuspended(defineComponent({
		setup() {
			result = composable()
			return () => null
		},
	}), { route: useRouter().currentRoute.value.fullPath })
	return { result, unmount: () => wrapper.unmount() }
}

export interface Deferred<T> {
	promise: Promise<T>
	resolve: (value: T) => void
	reject: (error: unknown) => void
}

export function deferred<T>(): Deferred<T> {
	let resolve!: (value: T) => void
	let reject!: (error: unknown) => void
	const promise = new Promise<T>((res, rej) => {
		resolve = res
		reject = rej
	})
	return { promise, resolve, reject }
}

export function file(id: string, createdAt = '2026-01-01T00:00:00Z', patch: Partial<FileItem> = {}): FileItem {
	return {
		id,
		name: `${id}.txt`,
		mimeType: 'text/plain',
		size: 1,
		createdAt,
		revision: 1,
		folderId: null,
		tags: [],
		contentUrl: `/f/${id}`,
		shareUrl: null,
		thumbnailUrl: null,
		width: null,
		height: null,
		takenAt: null,
		matches: null,
		automation: null,
		durationMs: null,
		textUrl: null,
		...patch,
	}
}

export function page(items: FileItem[], nextCursor: string | null = null, total: number | null = items.length) {
	return { data: { items, nextCursor, total } }
}
