import type * as Api from '~/api/generated'
import type { DemoFile, DemoStore } from './store'
import { notFound } from './http'
import { hasTranscript } from './transcripts'

/** Builds API responses from the store, deriving counts and links the way the server does. */

export function activeShare(share: Api.ShareListItem, now = Date.now()) {
	return !share.revokedAt && (!share.expiresAt || Date.parse(share.expiresAt) > now) && (share.maxDownloads === null || share.downloads < share.maxDownloads)
}

export function shareItem(share: Api.ShareListItem): Api.ShareItem {
	const { file: _f, folder: _d, fileCount: _c, preview: _p, ...item } = share
	return { ...item, active: activeShare(share) }
}

function fileShares(store: DemoStore, id: string) {
	return store.state.shares.filter(s => s.kind === 'file' && s.file?.id === id)
}

const shownRunStates = new Set(['queued', 'running', 'retrying', 'waiting', 'canceling', 'needs_attention', 'failed', 'completed_with_errors'])

/** Like the server: each workflow's latest run on the file, while it's going or needs a look. */
function fileRuns(store: DemoStore, id: string): Api.FileRunItem[] {
	const latest = new Map<string, Api.WorkflowRunDetail>()
	for (const r of store.state.runs) {
		if (r.run.subjectFileId !== id || r.run.test || r.run.historyDeleted) continue
		const seen = latest.get(r.run.workflowId)
		if (!seen || r.run.createdAt > seen.run.createdAt) latest.set(r.run.workflowId, r)
	}
	return [...latest.values()].filter(r => shownRunStates.has(r.run.state)).map(r => ({
		runId: r.run.id,
		workflowId: r.run.workflowId,
		workflowName: store.state.workflows.find(w => w.workflow.id === r.run.workflowId)?.workflow.name ?? null,
		state: r.run.state,
		createdAt: r.run.createdAt,
		completedAt: r.run.completedAt,
		errorMessage: r.run.errorMessage,
	})).sort((a, b) => b.createdAt.localeCompare(a.createdAt))
}

export function automation(store: DemoStore, id: string): Api.FileAutomationStatus | null {
	const runs = store.state.runs.filter(r => r.run.subjectFileId === id && !r.run.test)
	const running = runs.filter(r => ['queued', 'running', 'retrying', 'waiting'].includes(r.run.state)).length
	const attention = runs.find(r => r.run.state === 'needs_attention')
	if (attention) return { state: 'attention', running, runId: attention.run.id, processing: null, startsWhenProcessed: false }
	if (running) return { state: 'running', running, runId: null, processing: null, startsWhenProcessed: false }
	return null
}

/** Like the server, names the workflow behind a value as it is called now, or not at all once it's deleted. */
export function provenance(store: DemoStore, p: Api.ProvenanceItem): Api.ProvenanceItem {
	const workflowName = p.workflowId ? store.state.workflows.find(w => w.workflow.id === p.workflowId)?.workflow.name ?? null : null
	return { ...p, workflowName }
}

export function fileFields(store: DemoStore, fields: Api.FileFieldItem[]): Api.FileFieldItem[] {
	return fields.map(f => ({ ...f, provenance: provenance(store, f.provenance) }))
}

export function fileAttachments(store: DemoStore, attachments: Api.AttachmentItem[]): Api.AttachmentItem[] {
	return attachments.map(a => ({ ...a, provenance: provenance(store, a.provenance) }))
}

export function fileDetail(store: DemoStore, file: DemoFile): Api.FileDetail {
	return {
		...file.detail,
		fields: fileFields(store, file.detail.fields),
		attachments: fileAttachments(store, file.detail.attachments),
		shares: fileShares(store, file.detail.id).map(shareItem),
		runs: fileRuns(store, file.detail.id),
		copies: null,
	}
}

export function fileListItem(store: DemoStore, file: DemoFile, matches: Api.SearchMatch[] | null = null, matchedIn: Api.FileListItem['matchedIn'] = null): Api.FileListItem {
	const d = file.detail
	const share = fileShares(store, d.id).filter(s => activeShare(s)).sort((a, b) => a.createdAt.localeCompare(b.createdAt))[0]
	return {
		id: d.id,
		name: d.name,
		mimeType: d.mimeType,
		size: d.size,
		createdAt: d.createdAt,
		revision: d.revision,
		folderId: d.folderId,
		tags: [...d.tags].sort((a, b) => a.name.localeCompare(b.name)),
		contentUrl: d.contentUrl,
		shareUrl: share?.url ?? null,
		thumbnailUrl: d.thumbnailUrl,
		width: d.width,
		height: d.height,
		takenAt: d.takenAt,
		matches,
		automation: automation(store, d.id),
		durationMs: d.media?.durationMs ?? null,
		textUrl: d.attachments.find(a => a.name.toLowerCase() === 'document text')?.contentUrl ?? null,
		matchedIn,
		hasTranscript: hasTranscript(file),
	}
}

export function folderItem(store: DemoStore, folder: DemoStore['state']['folders'][number]): Api.FolderItem {
	const { trashedAt: _, ...item } = folder
	return { ...item, fileCount: store.liveFiles().filter(f => f.detail.folderId === folder.id).length }
}

export function tagItem(store: DemoStore, tag: DemoStore['state']['tags'][number]): Api.TagItem {
	return { ...tag, fileCount: store.liveFiles().filter(f => f.detail.tags.some(t => t.id === tag.id)).length }
}

export function fieldItem(store: DemoStore, field: DemoStore['state']['fields'][number]): Api.FieldItem {
	return { ...field, fileCount: store.liveFiles().filter(f => f.detail.fields.some(v => v.fieldId === field.id)).length }
}

export function requireFile(store: DemoStore, id: string) {
	const file = store.file(id)
	if (!file) throw notFound('file')
	return file
}

export function requireFolder(store: DemoStore, id: string) {
	const folder = store.folder(id)
	if (!folder) throw notFound('folder')
	return folder
}

export function sharedFile(file: DemoFile): Api.SharedFile {
	const d = file.detail
	return { id: d.id, name: d.name, mimeType: d.mimeType, size: d.size, contentUrl: d.contentUrl, thumbnailUrl: d.thumbnailUrl }
}

export function touch(store: DemoStore, file: DemoFile) {
	file.detail.revision += 1
	store.changed('files.changed', { fileIds: [file.detail.id] })
}

export function randomCode(length = 10) {
	const alphabet = 'abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789'
	const bytes = crypto.getRandomValues(new Uint8Array(length))
	return Array.from(bytes, b => alphabet[b % alphabet.length]).join('')
}
