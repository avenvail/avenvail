import type * as Api from '~/api/generated'
import { demoStorageEvent } from '~/utils/demo'
import { attachDocumentText, boundedText, documentTextName, processingItem, readsText } from './documents'
import { sourceEmail } from './mailbox'
import { transcribeSample } from './transcripts'

/** What `demo/scripts/snapshot.mjs` saved from a real instance. `public/demo-seed.json` is checked against the API contract. */
export interface Snapshot {
	capturedAt: string
	instance: Api.InstanceInfo
	me: Api.Me
	folders: Api.FolderItem[]
	tags: Api.TagItem[]
	fields: Api.FieldItem[]
	files: { detail: Api.FileDetail, text: string | null, thumbnailType: string | null, origin?: string | null }[]
	shares: Api.ShareListItem[]
	uploadLinks: Api.UploadLinkItem[]
	shortLinks: Api.ShortLinkItem[]
	workflows: { detail: Api.WorkflowDetail, runs: Api.WorkflowRunDetail[] }[]
	connections: { detail: Api.ConnectionItem, usage: Api.ItemListOfUsageItem | null }[]
	catalog: {
		nodes: Api.NodeItem[]
		connectionTypes: Api.TypesResponse
	}
}

/** Where a file's bytes live: shipped with the demo, or uploaded by the visitor and kept in this tab. */
export type Content = { asset: string, thumbnail: string | null, thumbnailType: string | null } | { blob: string }

export interface DemoFile {
	detail: Omit<Api.FileDetail, 'shares' | 'runs' | 'copies'>
	content: Content
	text: string | null
	/** Text of attachments, with the step type that made each one. */
	attachmentTexts: Record<string, { text: string, from: string | null }>
	origin: string | null
	trashedAt: string | null
	/** The email it was saved from. Only workflow steps read it. */
	email?: ReturnType<typeof sourceEmail>
}

export interface DemoState {
	version: number
	me: Api.Me
	instance: Api.InstanceInfo
	folders: (Omit<Api.FolderItem, 'fileCount'> & { trashedAt: string | null })[]
	tags: Omit<Api.TagItem, 'fileCount'>[]
	fields: Omit<Api.FieldItem, 'fileCount'>[]
	files: DemoFile[]
	shares: Api.ShareListItem[]
	uploadLinks: Api.UploadLinkItem[]
	shortLinks: Api.ShortLinkItem[]
	workflows: Api.WorkflowDetail[]
	runs: Api.WorkflowRunDetail[]
	connections: Api.ConnectionItem[]
	recentNodes: string[]
}

export const stateVersion = 2
const storageKey = 'avenvail-demo:state'
const isoDateTime = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$/

/** Rewrites every timestamp in a value. */
export function mapDates<T>(value: T, map: (ms: number) => number): T {
	if (typeof value === 'string') return (isoDateTime.test(value) ? new Date(map(Date.parse(value))).toISOString() : value) as T
	if (Array.isArray(value)) return value.map(item => mapDates(item, map)) as T
	if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, mapDates(v, map)])) as T
	return value
}

const hour = 3_600_000

/**
 * The snapshot server seeded everything within a few minutes. This spreads the uploads back over a few weeks, newest
 * a few minutes ago, and keeps what happened after each upload (runs, shares) the same few seconds after it.
 */
export function spreadDates(snapshot: Snapshot, now: number): Snapshot {
	const anchors = [...new Set(snapshot.files.map(f => Date.parse(f.detail.createdAt)))].sort((a, b) => a - b)
	if (!anchors.length) return snapshot
	const last = anchors.length - 1
	const placed: number[] = []
	placed[last] = now - 5 * 60_000 - (Date.parse(snapshot.capturedAt) - anchors[last]!)
	for (let i = last - 1; i >= 0; i--) {
		const age = last - i
		const gap = (0.2 + ((i * 7919) % 97) / 40) * (1 + age / 5) * hour
		placed[i] = placed[i + 1]! - Math.max(gap, anchors[i + 1]! - anchors[i]!)
	}
	const map = (ms: number) => {
		let k = 0
		while (k < last && anchors[k + 1]! <= ms) k++
		return placed[k]! + (ms - anchors[k]!)
	}
	return renameDated(mapDates(snapshot, map))
}

const pad = (n: number) => String(n).padStart(2, '0')

/** Names that the Organize screenshots workflow built from upload times follow the new times. */
function renameDated(snapshot: Snapshot): Snapshot {
	const swaps: [string, string][] = []
	for (const { detail } of snapshot.files) {
		const match = /^screenshot \d{4}-\d{2}-\d{2} \d{6}/.exec(detail.name)
		if (!match) continue
		const d = new Date(detail.createdAt)
		swaps.push([match[0], `screenshot ${d.getUTCFullYear()}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())} ${pad(d.getUTCHours())}${pad(d.getUTCMinutes())}${pad(d.getUTCSeconds())}`])
	}
	for (const folder of snapshot.folders) {
		if (!/^\d{4}-\d{2}$/.test(folder.name)) continue
		const newest = snapshot.files.filter(f => f.detail.folderId === folder.id).map(f => f.detail.createdAt).sort().at(-1)
		if (newest) swaps.push([`"${folder.name}"`, `"${newest.slice(0, 7)}"`], [`/${folder.name}"`, `/${newest.slice(0, 7)}"`])
	}
	let json = JSON.stringify(snapshot)
	for (const [from, to] of swaps) json = json.replaceAll(from, to)
	return JSON.parse(json) as Snapshot
}

/** Links in the snapshot name the address it was captured for; they should open wherever the demo is served. */
export function withOrigin(snapshot: Snapshot, origin: string): Snapshot {
	const captured = snapshot.instance.baseUrl.replace(/\/+$/, '')
	if (!captured || captured === origin) return snapshot
	return JSON.parse(JSON.stringify(snapshot).replaceAll(captured, origin)) as Snapshot
}

export function stateFromSnapshot(snapshot: Snapshot, now = Date.now()): DemoState {
	const s = spreadDates(snapshot, now)
	return {
		version: stateVersion,
		me: s.me,
		instance: s.instance,
		folders: s.folders.map(({ fileCount: _, ...folder }) => ({ ...folder, trashedAt: null })),
		tags: s.tags.map(({ fileCount: _, ...tag }) => tag),
		fields: s.fields.map(({ fileCount: _, ...field }) => field),
		files: s.files.map(({ detail: { shares: _s, runs: _r, copies: _c, ...detail }, text, thumbnailType, origin }) => processSeeded({
			detail,
			content: { asset: `/demo-files/${detail.id}`, thumbnail: detail.thumbnailUrl ? `/demo-files/${detail.id}.thumbnail` : null, thumbnailType },
			text,
			attachmentTexts: {},
			origin: origin ?? null,
			trashedAt: null,
			email: sourceEmail(detail.name, detail.createdAt),
		})),
		shares: s.shares,
		uploadLinks: s.uploadLinks,
		shortLinks: s.shortLinks,
		workflows: s.workflows.map(w => w.detail),
		runs: s.workflows.flatMap(w => w.runs),
		connections: s.connections.map(c => c.detail),
		recentNodes: [],
	}
}

/** Fills in what the server's PDF thumbnail and Document text processors make, for files captured without it. */
function processSeeded(file: DemoFile): DemoFile {
	const d = file.detail
	if (d.mimeType === 'application/pdf' && !d.thumbnailUrl) {
		d.thumbnailUrl = `/api/v1/files/${d.id}/thumbnail`
		d.processing = [...d.processing, processingItem('avenvail.documents.pdf-thumbnail', 'PDF thumbnails', d.createdAt)]
	}
	if (file.text && readsText(d.mimeType)) {
		const captured = d.attachments.find(a => a.name === documentTextName)
		if (!captured) {
			attachDocumentText(file, crypto.randomUUID(), file.text, d.createdAt)
		}
		else {
			file.attachmentTexts[captured.id] ??= { text: boundedText(file.text).trim(), from: null }
			file.text = null
		}
	}
	transcribeSample(file)
	return file
}

type Listener = (event: string, change: Record<string, unknown>) => void
/** Library events that can start workflows. */
export type LibraryEvent = 'file-uploaded' | 'file-processed' | 'tag-added' | 'field-changed'
/** The run whose step caused an event, so workflows can't start each other in a loop. */
export interface EventOrigin { workflowId: string, runId: string, depth: number, ancestry: string[] }
type Hook = (event: LibraryEvent, file: DemoFile, detail?: string, origin?: EventOrigin, values?: Record<string, unknown>) => void

/** The demo's in-tab database. Saved to sessionStorage, so it survives reloads and is gone with the tab. */
export class DemoStore {
	state: DemoState
	private listeners = new Set<Listener>()
	private hooks = new Set<Hook>()
	private saveTimer: ReturnType<typeof setTimeout> | null = null
	/** True while the last save didn't fit in sessionStorage. */
	storageFull = false

	/** True when the state came from the snapshot rather than an earlier visit in this tab. */
	readonly fresh: boolean

	constructor(readonly snapshot: Snapshot, private readonly storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> | null) {
		const saved = this.load()
		this.fresh = !saved
		this.state = saved ?? stateFromSnapshot(snapshot)
	}

	private load(): DemoState | null {
		try {
			const saved = this.storage?.getItem(storageKey)
			const state = saved ? JSON.parse(saved) as DemoState : null
			if (state?.version !== stateVersion) return null
			state.me.timeZoneNoticePending ??= false
			for (const w of state.workflows) w.draft ??= structuredClone(w.published)
			return state
		}
		catch {
			return null
		}
	}

	/** Bumped by every reset: runs and uploads that started before it stop instead of touching the new library. */
	generation = 0
	private reservations = new Map<number, number>()

	/** Bytes held for uploads still being stored. */
	get reservedBytes() {
		return this.reservations.get(this.generation) ?? 0
	}

	/** Holds room for an upload against the tab's allowance; call the returned function when it's stored or failed. */
	reserve(bytes: number) {
		const generation = this.generation
		this.reservations.set(generation, (this.reservations.get(generation) ?? 0) + bytes)
		let released = false
		return () => {
			if (released) return
			released = true
			const left = (this.reservations.get(generation) ?? 0) - bytes
			if (left > 0) this.reservations.set(generation, left)
			else this.reservations.delete(generation)
		}
	}

	reset() {
		this.generation++
		this.state = stateFromSnapshot(this.snapshot)
		this.storage?.removeItem(storageKey)
	}

	/** Call after every change: saves soon and tells open pages what changed. */
	changed(event: string, change: Record<string, unknown> = {}) {
		this.saveSoon()
		for (const listener of this.listeners) listener(event, change)
	}

	subscribe(listener: Listener) {
		this.listeners.add(listener)
		return () => { this.listeners.delete(listener) }
	}

	emit(event: LibraryEvent, file: DemoFile, detail?: string, origin?: EventOrigin, values?: Record<string, unknown>) {
		for (const hook of this.hooks) hook(event, file, detail, origin, values)
	}

	onLibraryEvent(hook: Hook) {
		this.hooks.add(hook)
		return () => { this.hooks.delete(hook) }
	}

	private saveSoon() {
		if (!this.storage || this.saveTimer) return
		this.saveTimer = setTimeout(() => this.save(), 200)
	}

	/** Writes pending changes now: the tab calls this when the page unloads, so a quick reload keeps them. */
	save() {
		if (this.saveTimer) clearTimeout(this.saveTimer)
		this.saveTimer = null
		let full = false
		try {
			this.storage?.setItem(storageKey, JSON.stringify(this.state))
		}
		catch {
			full = true
		}
		if (full !== this.storageFull) {
			this.storageFull = full
			globalThis.dispatchEvent?.(new CustomEvent(demoStorageEvent, { detail: { full } }))
		}
	}

	id() {
		return crypto.randomUUID()
	}

	now() {
		return new Date().toISOString()
	}

	get catalog() {
		return this.snapshot.catalog
	}

	// Lookups that skip trashed items.
	file(id: string) {
		return this.state.files.find(f => f.detail.id === id && !f.trashedAt) ?? null
	}

	folder(id: string) {
		return this.state.folders.find(f => f.id === id && !f.trashedAt) ?? null
	}

	liveFiles() {
		return this.state.files.filter(f => !f.trashedAt)
	}

	liveFolders() {
		return this.state.folders.filter(f => !f.trashedAt)
	}

	/** The folder and everything under it. */
	folderTree(id: string): Set<string> {
		const ids = new Set([id])
		let grew = true
		while (grew) {
			grew = false
			for (const folder of this.state.folders) {
				if (folder.parentId && ids.has(folder.parentId) && !ids.has(folder.id)) {
					ids.add(folder.id)
					grew = true
				}
			}
		}
		return ids
	}
}
