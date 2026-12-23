import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { DemoFile, DemoStore, EventOrigin } from './store'
import * as H from '~/api/generated/msw.gen'
import { deleteBlob, getBlob, putBlob } from './blobs'
import { detectType, email, isInlineImage, plainText, servingHeaders, sniffBytes } from './contentTypes'
import { pdfThumbnail } from './pdfThumbnails'
import { attachDocumentText, boundedText, docx, docxText, maxTextBytes, pdfText, processingItem, readsText } from './documents'
import { hasTranscript } from './transcripts'
import { readMedia, videoThumbnail } from './videoThumbnails'
import { notFound, on, Problem, query } from './http'
import { parse, search, sortResults, type SearchResult } from './search'
import { automation, fieldItem, fileAttachments, fileDetail, fileFields, fileListItem, folderItem, requireFile, requireFolder, tagItem, touch } from './views'

/** Videos the browser can play get a poster drawn from a frame, like the media worker's. */
function hasPoster(type: string) {
	return type === 'video/mp4' || type === 'video/webm'
}

async function content(store: DemoStore, file: DemoFile, thumbnail: boolean, download: boolean) {
	let blob: Blob | null = null
	let type = file.detail.mimeType
	if ('blob' in file.content) {
		blob = await getBlob(file.content.blob)
		if (blob && thumbnail && type === 'application/pdf') {
			blob = await pdfThumbnail(file.content.blob, blob)
			type = 'image/webp'
		}
		else if (blob && thumbnail && hasPoster(type)) {
			blob = await videoThumbnail(file.content.blob, blob)
			type = 'image/webp'
		}
	}
	else {
		const drawn = thumbnail && !file.content.thumbnail && type === 'application/pdf'
		const path = thumbnail && !drawn ? file.content.thumbnail : file.content.asset
		if (thumbnail && file.content.thumbnailType) type = file.content.thumbnailType
		if (path) {
			const res = await fetch(path)
			if (res.ok) blob = await res.blob()
		}
		if (blob && drawn) {
			blob = await pdfThumbnail(file.detail.id, blob)
			type = 'image/webp'
		}
	}
	if (!blob || (thumbnail && !isInlineImage(type))) return new Response(null, { status: 404 })
	return new Response(blob, { headers: servingHeaders(type, file.detail.name, download) })
}

function scopeFiles(store: DemoStore, folder: string | null, recursive: boolean, ids: string[]) {
	let files = store.liveFiles()
	if (folder === 'root') files = files.filter(f => f.detail.folderId === null)
	else if (folder) {
		requireFolder(store, folder)
		const scope = recursive ? store.folderTree(folder) : new Set([folder])
		files = files.filter(f => f.detail.folderId !== null && scope.has(f.detail.folderId))
	}
	if (ids.length) files = files.filter(f => ids.includes(f.detail.id))
	return files
}

export function ensureTag(store: DemoStore, name: string) {
	const trimmed = name.trim()
	if (!trimmed) throw new Problem(400, 'tag_name_required', 'A tag needs a name.')
	let tag = store.state.tags.find(t => t.name.toLowerCase() === trimmed.toLowerCase())
	if (!tag) {
		tag = { id: store.id(), name: trimmed, createdAt: store.now() }
		store.state.tags.push(tag)
		store.changed('tags.changed')
	}
	return tag
}

export function addTag(store: DemoStore, file: DemoFile, name: string, origin?: EventOrigin) {
	const tag = ensureTag(store, name)
	if (!file.detail.tags.some(t => t.id === tag.id)) {
		file.detail.tags.push({ id: tag.id, name: tag.name })
		touch(store, file)
		store.emit('tag-added', file, tag.id, origin)
	}
	return tag
}

function trashFile(store: DemoStore, file: DemoFile) {
	file.trashedAt = store.now()
	for (const share of store.state.shares) {
		if (share.file?.id === file.detail.id && !share.revokedAt) share.revokedAt = store.now()
	}
	store.changed('files.removed', { fileIds: [file.detail.id] })
}

function moveFile(store: DemoStore, file: DemoFile, folderId: string | null) {
	if (folderId) requireFolder(store, folderId)
	file.detail.folderId = folderId
	touch(store, file)
}

function nameTaken(store: DemoStore, parentId: string | null, name: string, except?: string) {
	return store.liveFolders().some(f => f.parentId === parentId && f.name.toLowerCase() === name.toLowerCase() && f.id !== except)
}

async function imageSize(blob: Blob, type: string): Promise<[number, number] | [null, null]> {
	if (!isInlineImage(type) || typeof createImageBitmap === 'undefined') return [null, null]
	try {
		const bitmap = await createImageBitmap(blob)
		const size: [number, number] = [bitmap.width, bitmap.height]
		bitmap.close()
		return size
	}
	catch {
		return [null, null]
	}
}

export const demoUploadAllowance = 100 * 1024 * 1024

export function uploadedBytes(store: DemoStore) {
	return store.state.files.reduce((sum, f) => sum + ('blob' in f.content ? f.detail.size : 0), 0)
}

/** Stores an upload in the tab and hands it to the workflow simulator. */
export async function storeUpload(store: DemoStore, blob: File, folderId: string | null, origin: string | null): Promise<DemoFile> {
	const limit = store.state.instance.maxUploadBytes
	if (blob.size > limit) throw new Problem(413, 'upload_too_large', 'The file is too large.', { maxBytes: limit })
	if (uploadedBytes(store) + store.reservedBytes + blob.size > demoUploadAllowance) {
		throw new Problem(413, 'demo_upload_allowance', `The demo keeps up to ${demoUploadAllowance / 1024 / 1024} MB of uploads per tab. Delete files for good, or reset the demo, to make room.`)
	}
	if (folderId) requireFolder(store, folderId)
	const release = store.reserve(blob.size)
	const generation = store.generation
	const id = store.id()
	try {
		const mimeType = detectType(new Uint8Array(await blob.slice(0, sniffBytes).arrayBuffer()), blob.name)
		await putBlob(id, blob)
		const [width, height] = await imageSize(blob, mimeType)
		const text = mimeType === plainText || mimeType === email ? boundedText(await blob.slice(0, maxTextBytes + 4).text()) : null
		if (store.generation !== generation) {
			await deleteBlob(id)
			throw new Problem(409, 'demo_reset', 'The demo was reset while this file was uploading.')
		}
		return addUpload(store, blob, id, folderId, origin, mimeType, width, height, text)
	}
	finally {
		release()
	}
}

function addUpload(store: DemoStore, blob: File, id: string, folderId: string | null, origin: string | null, mimeType: string, width: number | null, height: number | null, text: string | null) {
	const now = store.now()
	const file: DemoFile = {
		detail: {
			id,
			name: blob.name,
			originalName: blob.name,
			mimeType,
			size: blob.size,
			createdAt: now,
			revision: 1,
			folderId,
			tags: [],
			contentUrl: `/api/v1/files/${id}/content`,
			thumbnailUrl: isInlineImage(mimeType) || mimeType === 'application/pdf' || hasPoster(mimeType) ? `/api/v1/files/${id}/thumbnail` : null,
			width,
			height,
			takenAt: null,
			processing: [],
			fields: [],
			attachments: [],
			createdBy: null,
			media: null,
		},
		content: { blob: id },
		text,
		attachmentTexts: {},
		origin,
		trashedAt: null,
	}
	store.state.files.push(file)
	store.changed('files.changed', { fileIds: [id], reasons: ['uploaded'] })
	store.emit('file-uploaded', file)
	void processed(store, file, blob)
	return file
}

/** Reads a video's or song's media details, a document's text and a PDF's thumbnail, as the workers and processors do after an upload, then starts File processing completed workflows with their outcome. */
async function processed(store: DemoStore, file: DemoFile, blob: Blob) {
	const generation = store.generation
	const type = file.detail.mimeType
	const read = await readMedia(blob, type)
	const extracted = type === 'application/pdf' ? await pdfText(blob) : type === docx ? await docxText(blob) : file.text ?? ''
	const thumbnail = type === 'application/pdf' && 'blob' in file.content ? await pdfThumbnail(file.content.blob, blob) : null
	if (store.generation !== generation || !store.state.files.includes(file)) return
	if (read) {
		file.detail.media = read.media
		file.detail.width = read.width
		file.detail.height = read.height
	}
	const textFailed = readsText(type) && extracted === null
	if (type === 'application/pdf') {
		if (!thumbnail) file.detail.thumbnailUrl = null
		file.detail.processing.push(processingItem('avenvail.documents.pdf-thumbnail', 'PDF thumbnails', store.now(), !thumbnail))
	}
	if (readsText(type)) {
		if (textFailed) file.detail.processing.push(processingItem('avenvail.documents.text', 'Document text', store.now(), true))
		else attachDocumentText(file, store.id(), extracted ?? '', store.now())
	}
	if (read || readsText(type) || type === 'application/pdf') touch(store, file)
	const media = /^(?:video|audio)\//.test(type)
	const failed = (media && !read) || textFailed || (type === 'application/pdf' && !thumbnail)
	if (file.trashedAt) return
	store.emit('file-processed', file, undefined, undefined, { failed, waiting: false, hasTranscript: hasTranscript(file) })
}

/** Finishes processing that a reload cut short: uploads without their PDF thumbnail or Document text outcome yet. */
export async function resumeProcessing(store: DemoStore) {
	for (const file of [...store.state.files]) {
		if (!('blob' in file.content)) continue
		const done = (processor: string) => file.detail.processing.some(p => p.processor === processor)
		const type = file.detail.mimeType
		if (!(type === 'application/pdf' && !done('avenvail.documents.pdf-thumbnail')) && !(readsText(type) && !done('avenvail.documents.text'))) continue
		const generation = store.generation
		const blob = await getBlob(file.content.blob)
		if (blob && store.generation === generation && store.state.files.includes(file)) void processed(store, file, blob)
	}
}

export function uploadResponse(store: DemoStore, file: DemoFile): Api.UploadResponse {
	const d = file.detail
	return {
		id: d.id,
		name: d.name,
		mimeType: d.mimeType,
		size: d.size,
		url: `${store.state.instance.baseUrl}${d.contentUrl}`,
		shareUrl: null,
		thumbnailUrl: d.thumbnailUrl,
		deletionUrl: `${store.state.instance.baseUrl}/api/v1/files/${d.id}`,
		processingStatus: 'done',
		state: 'active',
		copies: null,
	}
}

function trashItems(store: DemoStore): Api.TrashItem[] {
	const retention = store.state.instance.trashRetentionDays * 86_400_000
	const files = store.state.files.filter(f => f.trashedAt && !(f.detail.folderId && store.state.folders.find(d => d.id === f.detail.folderId)?.trashedAt)).map(f => ({
		id: f.detail.id,
		kind: 'file' as const,
		name: f.detail.name,
		mimeType: f.detail.mimeType,
		size: f.detail.size,
		fileCount: 1,
		trashedAt: f.trashedAt!,
		purgeAt: new Date(Date.parse(f.trashedAt!) + retention).toISOString(),
		revokedShares: 0,
	}))
	const folders = store.state.folders.filter(d => d.trashedAt && !(d.parentId && store.state.folders.find(p => p.id === d.parentId)?.trashedAt)).map((d) => {
		const tree = store.folderTree(d.id)
		const inside = store.state.files.filter(f => f.detail.folderId && tree.has(f.detail.folderId))
		return {
			id: d.id,
			kind: 'folder' as const,
			name: d.name,
			mimeType: null,
			size: inside.reduce((sum, f) => sum + f.detail.size, 0),
			fileCount: inside.length,
			trashedAt: d.trashedAt!,
			purgeAt: new Date(Date.parse(d.trashedAt!) + retention).toISOString(),
			revokedShares: 0,
		}
	})
	return [...files, ...folders].sort((a, b) => b.trashedAt.localeCompare(a.trashedAt))
}

function restore(store: DemoStore, id: string): Api.RestoreResult {
	const file = store.state.files.find(f => f.detail.id === id && f.trashedAt)
	if (file) {
		if (file.detail.folderId && !store.folder(file.detail.folderId)) file.detail.folderId = null
		file.trashedAt = null
		touch(store, file)
		return { kind: 'file', file: fileDetail(store, file) }
	}
	const folder = store.state.folders.find(f => f.id === id && f.trashedAt)
	if (!folder) throw notFound('item')
	const tree = store.folderTree(folder.id)
	for (const f of store.state.folders) if (tree.has(f.id)) f.trashedAt = null
	for (const f of store.state.files) if (f.detail.folderId && tree.has(f.detail.folderId)) f.trashedAt = null
	if (folder.parentId && !store.folder(folder.parentId)) folder.parentId = null
	store.changed('folders.changed', { folderIds: [folder.id] })
	store.changed('files.changed', {})
	return { kind: 'folder', folder: folderItem(store, folder) }
}

function purge(store: DemoStore, id: string) {
	const folder = store.state.folders.find(f => f.id === id && f.trashedAt)
	const tree = folder ? store.folderTree(folder.id) : new Set<string>()
	const gone = (f: DemoFile) => (f.detail.id === id && !!f.trashedAt) || (!!f.detail.folderId && tree.has(f.detail.folderId))
	for (const file of store.state.files.filter(gone)) {
		if ('blob' in file.content) void deleteBlob(file.content.blob)
	}
	store.state.files = store.state.files.filter(f => !gone(f))
	store.state.folders = store.state.folders.filter(f => !tree.has(f.id))
	store.changed('files.removed', { fileIds: [id] })
}

function setField(store: DemoStore, file: DemoFile, fieldId: string, value: unknown, provenance: Partial<Api.ProvenanceItem> = {}, origin?: EventOrigin) {
	const field = store.state.fields.find(f => f.id === fieldId)
	if (!field) throw notFound('field')
	if (field.type === 'number' && value !== null && Number.isNaN(Number(value))) throw new Problem(400, 'field_value_invalid', `${field.label} needs a number.`)
	if (field.type === 'choice' && value !== null && !field.options.includes(String(value))) throw new Problem(400, 'field_value_invalid', `${field.label} must be one of its choices.`)
	const empty = value === null || value === undefined || value === ''
	const typed = field.type === 'number' && !empty ? Number(value) : value
	const current = file.detail.fields.find(f => f.fieldId === fieldId)
	if (empty ? !current : current && JSON.stringify(current.value) === JSON.stringify(typed)) return file.detail.fields
	const previous = current?.value ?? null
	file.detail.fields = file.detail.fields.filter(f => f.fieldId !== fieldId)
	if (!empty) {
		file.detail.fields.push({
			fieldId,
			key: field.key,
			label: field.label,
			type: field.type,
			value: typed as Api.JsonNode,
			provenance: { source: 'user', tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at: store.now(), ...provenance },
		})
	}
	touch(store, file)
	store.emit('field-changed', file, fieldId, origin, { fieldId, value: empty ? null : typed, previous })
	return file.detail.fields
}

export { setField }

export function libraryHandlers(store: DemoStore): HttpHandler[] {
	return [
		on(H.handleGetSetupStatus, () => ({ required: false })),
		on(H.handleGetMe, () => store.state.me),
		on(H.handleGetInstance, () => store.state.instance),

		on(H.handleListFiles, (info) => {
			const p = query(info)
			const q = p.get('q') ?? ''
			const types = p.getAll('type')
			const tags = p.getAll('tag')
			const files = scopeFiles(store, p.get('folder'), p.get('recursive') === 'true', p.getAll('id'))
			const legacy = [...types.map(t => `type:${t}`)].join(' ')
			let results = search(store, files, `${q} ${legacy}`.trim())
			if (tags.length) {
				results = results.filter(r => p.get('match') === 'any' ? tags.some(t => r.file.detail.tags.some(x => x.id === t)) : tags.every(t => r.file.detail.tags.some(x => x.id === t)))
			}
			const onlyInText = (r: SearchResult) => !!r.matchedIn?.length && r.matchedIn.every(k => k === 'attachment')
			if (p.get('only') === 'contents') results = results.filter(onlyInText)
			if (p.get('only') === 'other') results = results.filter(r => !onlyInText(r))
			const sorted = sortResults(results, ({ name: 'name-asc', size: 'size-desc' } as Record<string, string>)[p.get('sort') ?? ''] ?? p.get('sort') ?? 'newest')
			const limit = Math.min(Math.max(Number(p.get('limit') ?? 60), 1), 200)
			const start = Number(p.get('cursor') ?? 0)
			const page = sorted.slice(start, start + limit)
			return {
				items: page.map(r => fileListItem(store, r.file, r.matches, r.matchedIn)),
				nextCursor: start + limit < sorted.length ? String(start + limit) : null,
				total: start === 0 ? sorted.length : null,
			}
		}),
		on(H.handleParseSearchQuery, info => ({ parts: parse(store, query(info).get('q') ?? ''), problems: [] })),
		on(H.handleGetFilesAutomation, (info) => {
			const ids = query(info).getAll('id')
			return { items: ids.flatMap((id) => {
				const status = automation(store, id)
				return status ? [{ fileId: id, status }] : []
			}) }
		}),
		on(H.handleListDuplicates, () => ({ items: [], nextCursor: null, total: 0, totalWasted: 0, totalExtra: 0 })),
		on(H.handleGetDuplicateGroup, () => { throw notFound('group') }),
		on(H.handleGetFile, ({ params }) => fileDetail(store, requireFile(store, params.id))),
		on(H.handleRenameFile, async ({ params, request }) => {
			const file = requireFile(store, params.id)
			const body = await request.json()
			const name = body.name?.trim()
			if (!name) throw new Problem(400, 'name_required', 'A file needs a name.')
			file.detail.name = name
			touch(store, file)
			return fileDetail(store, file)
		}),
		on(H.handleMoveFile, async ({ params, request }) => {
			const file = requireFile(store, params.id)
			moveFile(store, file, (await request.json()).folderId ?? null)
			return fileDetail(store, file)
		}),
		on(H.handleTrashFile, ({ params }) => {
			trashFile(store, requireFile(store, params.id))
			return undefined
		}),
		on(H.handleReprocessFile, ({ params }) => fileDetail(store, requireFile(store, params.id))),
		on(H.handleBulkFiles, async ({ request }) => {
			const body = await request.json()
			const items: Api.BulkItem[] = []
			let tag: Api.TagRef | null = null
			for (const id of body.ids ?? []) {
				const file = store.file(id)
				if (!file) {
					items.push({ id, ok: false, code: 'not_found', message: 'That file doesn\'t exist.' } as Api.BulkItem)
					continue
				}
				if (body.action === 'move') moveFile(store, file, body.folderId ?? null)
				else if (body.action === 'tag') {
					const added = addTag(store, file, body.tag ?? '')
					tag = { id: added.id, name: added.name }
				}
				else if (body.action === 'untag') {
					file.detail.tags = file.detail.tags.filter(t => t.id !== body.tagId)
					touch(store, file)
				}
				else if (body.action === 'trash') trashFile(store, file)
				items.push({ id, ok: true, code: null, message: null } as Api.BulkItem)
			}
			const succeeded = items.filter(i => i.ok).length
			return { items, succeeded, failed: items.length - succeeded, trashed: body.action === 'trash' ? true : null, tag }
		}),
		on(H.handleGetFileContent, ({ params, request }) => {
			const file = requireFile(store, params.id)
			return content(store, file, false, new URL(request.url).searchParams.get('download') === '1')
		}),
		on(H.handleCheckFileContent, ({ params }) => {
			requireFile(store, params.id)
			return new Response(null, { status: 200 })
		}),
		on(H.handleGetFileThumbnail, ({ params }) => content(store, requireFile(store, params.id), true, false)),
		on(H.handleCheckFileThumbnail, ({ params }) => new Response(null, { status: requireFile(store, params.id).detail.thumbnailUrl ? 200 : 404 })),

		on(H.handleUploadFile, async ({ request }) => {
			const url = new URL(request.url)
			const form = await request.formData()
			const blob = form.get('file')
			if (!(blob instanceof File)) throw new Problem(400, 'file_required', 'Choose a file to upload.')
			const file = await storeUpload(store, blob, url.searchParams.get('folderId'), url.searchParams.get('origin'))
			return uploadResponse(store, file)
		}, 201),
		on(H.handleGetUploadState, ({ params }) => {
			const file = store.state.files.find(f => f.detail.id === params.fileId)
			if (!file) throw notFound('file')
			return { fileId: params.fileId, state: file.trashedAt ? 'deleted' as const : 'active' as const, runId: null }
		}),
		on(H.handleListUploadSessions, () => ({ items: [] })),

		on(H.handleListFolders, () => ({ items: store.liveFolders().map(f => folderItem(store, f)) })),
		on(H.handleCreateFolder, async ({ request }) => {
			const body = await request.json()
			const name = body.name?.trim()
			if (!name) throw new Problem(400, 'name_required', 'A folder needs a name.')
			if (body.parentId) requireFolder(store, body.parentId)
			if (nameTaken(store, body.parentId ?? null, name)) throw new Problem(409, 'folder_name_taken', 'A folder with that name is already here.')
			const folder = { id: store.id(), parentId: body.parentId ?? null, name, createdAt: store.now(), revision: 1, trashedAt: null }
			store.state.folders.push(folder)
			store.changed('folders.changed', { folderIds: [folder.id] })
			return folderItem(store, folder)
		}, 201),
		on(H.handleRenameFolder, async ({ params, request }) => {
			const folder = requireFolder(store, params.id)
			const name = (await request.json()).name?.trim()
			if (!name) throw new Problem(400, 'name_required', 'A folder needs a name.')
			if (nameTaken(store, folder.parentId, name, folder.id)) throw new Problem(409, 'folder_name_taken', 'A folder with that name is already here.')
			folder.name = name
			folder.revision += 1
			store.changed('folders.changed', { folderIds: [folder.id] })
			return folderItem(store, folder)
		}),
		on(H.handleMoveFolder, async ({ params, request }) => {
			const folder = requireFolder(store, params.id)
			const parentId = (await request.json()).folderId ?? null
			if (parentId && store.folderTree(folder.id).has(parentId)) throw new Problem(409, 'folder_cycle', 'A folder can\'t go inside itself.')
			if (parentId) requireFolder(store, parentId)
			folder.parentId = parentId
			folder.revision += 1
			store.changed('folders.changed', { folderIds: [folder.id] })
			return folderItem(store, folder)
		}),
		on(H.handleTrashFolder, ({ params }) => {
			const folder = requireFolder(store, params.id)
			const tree = store.folderTree(folder.id)
			const now = store.now()
			for (const f of store.state.folders) if (tree.has(f.id) && !f.trashedAt) f.trashedAt = now
			for (const f of store.state.files) if (f.detail.folderId && tree.has(f.detail.folderId) && !f.trashedAt) f.trashedAt = now
			store.changed('folders.changed', { folderIds: [...tree] })
			store.changed('files.removed', {})
			return undefined
		}),

		on(H.handleListTags, () => ({ items: store.state.tags.map(t => tagItem(store, t)).sort((a, b) => a.name.localeCompare(b.name)) })),
		on(H.handleCreateTag, async ({ request }) => tagItem(store, ensureTag(store, (await request.json()).name ?? '')), 201),
		on(H.handleRenameTag, async ({ params, request }) => {
			const tag = store.state.tags.find(t => t.id === params.id)
			if (!tag) throw notFound('tag')
			const name = (await request.json()).name?.trim()
			if (!name) throw new Problem(400, 'tag_name_required', 'A tag needs a name.')
			if (store.state.tags.some(t => t.id !== tag.id && t.name.toLowerCase() === name.toLowerCase())) throw new Problem(409, 'tag_name_taken', 'There is already a tag with that name.')
			tag.name = name
			for (const f of store.state.files) for (const ref of f.detail.tags) if (ref.id === tag.id) ref.name = name
			store.changed('tags.changed')
			store.changed('files.changed', {})
			return tagItem(store, tag)
		}),
		on(H.handleDeleteTag, ({ params }) => {
			store.state.tags = store.state.tags.filter(t => t.id !== params.id)
			for (const f of store.state.files) f.detail.tags = f.detail.tags.filter(t => t.id !== params.id)
			store.changed('tags.changed')
			store.changed('files.changed', {})
			return undefined
		}),
		on(H.handleMergeTag, async ({ params, request }) => {
			const target = (await request.json()).into
			const into = store.state.tags.find(t => t.id === target)
			if (!into || into.id === params.id) throw notFound('tag')
			for (const f of store.state.files) {
				if (!f.detail.tags.some(t => t.id === params.id)) continue
				f.detail.tags = f.detail.tags.filter(t => t.id !== params.id)
				if (!f.detail.tags.some(t => t.id === into.id)) f.detail.tags.push({ id: into.id, name: into.name })
			}
			store.state.tags = store.state.tags.filter(t => t.id !== params.id)
			store.changed('tags.changed')
			store.changed('files.changed', {})
			return tagItem(store, into)
		}),
		on(H.handleTagFile, async ({ params, request }) => {
			const file = requireFile(store, params.fileId)
			addTag(store, file, (await request.json()).name ?? '')
			return { tags: file.detail.tags }
		}),
		on(H.handleUntagFile, ({ params }) => {
			const file = requireFile(store, params.fileId)
			file.detail.tags = file.detail.tags.filter(t => t.id !== params.tagId)
			touch(store, file)
			return { tags: file.detail.tags }
		}),

		on(H.handleListFields, () => store.state.fields.map(f => fieldItem(store, f))),
		on(H.handleCreateField, async ({ request }) => {
			const body = await request.json()
			const label = body.label?.trim()
			if (!label) throw new Problem(400, 'field_label_required', 'A field needs a name.')
			const key = (body.key?.trim() || label).toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
			if (store.state.fields.some(f => f.key === key)) throw new Problem(409, 'field_key_taken', 'There is already a field with that key.')
			const field = { id: store.id(), key, label, type: (body.type ?? 'text') as Api.FieldItem['type'], options: body.options ?? [], showOnShares: body.showOnShares ?? false, searchable: body.searchable ?? body.type !== 'link', pluginId: null, createdAt: store.now() }
			store.state.fields.push(field)
			store.changed('fields.changed')
			return fieldItem(store, field)
		}, 201),
		on(H.handleUpdateField, async ({ params, request }) => {
			const field = store.state.fields.find(f => f.id === params.id)
			if (!field) throw notFound('field')
			const body = await request.json()
			if (body.label) field.label = body.label.trim()
			if (body.key) field.key = body.key.trim()
			if (body.type) field.type = body.type as Api.FieldItem['type']
			if (body.options) field.options = body.options
			if (body.showOnShares !== undefined && body.showOnShares !== null) field.showOnShares = body.showOnShares
			if (body.searchable !== undefined && body.searchable !== null) field.searchable = body.searchable
			for (const f of store.state.files) for (const v of f.detail.fields) if (v.fieldId === field.id) Object.assign(v, { key: field.key, label: field.label, type: field.type })
			store.changed('fields.changed')
			return fieldItem(store, field)
		}),
		on(H.handleDeleteField, ({ params }) => {
			store.state.fields = store.state.fields.filter(f => f.id !== params.id)
			for (const f of store.state.files) f.detail.fields = f.detail.fields.filter(v => v.fieldId !== params.id)
			store.changed('fields.changed')
			return undefined
		}),
		on(H.handleListFileFields, ({ params }) => fileFields(store, requireFile(store, params.fileId).detail.fields)),
		on(H.handleSetFileField, async ({ params, request }) => fileFields(store, setField(store, requireFile(store, params.fileId), params.fieldId, (await request.json()).value ?? null))),
		on(H.handleClearFileField, ({ params }) => fileFields(store, setField(store, requireFile(store, params.fileId), params.fieldId, null))),

		on(H.handleListAttachments, ({ params }) => fileAttachments(store, requireFile(store, params.fileId).detail.attachments)),
		on(H.handleGetAttachmentContent, ({ params }) => {
			const file = requireFile(store, params.fileId)
			const attachment = file.detail.attachments.find(a => a.id === params.id)
			if (!attachment) throw notFound('attachment')
			const type = attachment.kind === 'json' ? 'application/json' : attachment.kind === 'markdown' ? 'text/markdown' : 'text/plain'
			return new Response(file.attachmentTexts[attachment.id]?.text ?? '', { headers: { 'Content-Type': `${type}; charset=utf-8` } })
		}),
		on(H.handleDeleteAttachment, ({ params }) => {
			const file = requireFile(store, params.fileId)
			file.detail.attachments = file.detail.attachments.filter(a => a.id !== params.id)
			delete file.attachmentTexts[params.id]
			touch(store, file)
			return undefined
		}),

		on(H.handleListTrash, () => {
			const items = trashItems(store)
			return { items, nextCursor: null, count: items.length, totalSize: items.reduce((sum, i) => sum + i.size, 0), retentionDays: store.state.instance.trashRetentionDays }
		}),
		on(H.handleRestoreTrashItem, ({ params }) => restore(store, params.id)),
		on(H.handleDeleteTrashItem, ({ params }) => {
			purge(store, params.id)
			return undefined
		}),
		on(H.handleEmptyTrash, () => {
			const items = trashItems(store)
			for (const item of items) purge(store, item.id)
			return { deleted: items.length } as Api.EmptyResult
		}),
		on(H.handleBulkTrash, async ({ request }) => {
			const body = await request.json()
			const items: Api.BulkItem[] = []
			for (const id of body.ids ?? []) {
				if (body.action === 'restore') restore(store, id)
				else purge(store, id)
				items.push({ id, ok: true, code: null, message: null } as Api.BulkItem)
			}
			return { items, succeeded: items.length, failed: 0, trashed: null, tag: null }
		}),
	]
}
