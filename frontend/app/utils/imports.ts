import type * as Api from '~/api/generated'

export const importStateColor: Record<ImportRunState, 'neutral' | 'info' | 'success' | 'warning' | 'error'> = {
	scanning: 'info',
	ready: 'neutral',
	running: 'info',
	paused: 'warning',
	completed: 'success',
	canceled: 'neutral',
	failed: 'error',
}

export const unsupportedReasons = ['system_file', 'too_large', 'symlink', 'special_file', 'unreadable', 'too_deep', 'unsafe_path']

export interface ImportGroup {
	key: string
	icon: string
	count: number
	bytes: number
	tone: 'default' | 'muted' | 'warning' | 'error'
	filter: { state?: string, plan?: string, reason?: string, kind?: string }
}

function sum(rows: ImportGroupCount[]) {
	return { count: rows.reduce((n, r) => n + r.count, 0), bytes: rows.reduce((n, r) => n + r.bytes, 0) }
}

/** What the scan plans, grouped the way the preview shows it. */
export function previewGroups(groups: ImportGroupCount[]): ImportGroup[] {
	const files = groups.filter(g => g.kind === 'file')
	const folders = groups.filter(g => g.kind === 'folder')
	const links = groups.filter(g => g.kind === 'link')
	const skipped = (reason: string) => files.filter(g => g.plan === 'skip' && g.reason === reason)
	const result: ImportGroup[] = [
		{ key: 'filesToImport', icon: 'i-lucide-file-plus', tone: 'default', filter: { kind: 'file', plan: 'import' }, ...sum(files.filter(g => g.plan === 'import')) },
		{ key: 'filesPrivate', icon: 'i-lucide-lock', tone: 'default', filter: { kind: 'file', plan: 'import_privately' }, ...sum(files.filter(g => g.plan === 'import_privately')) },
		{ key: 'foldersToCreate', icon: 'i-lucide-folder-plus', tone: 'default', filter: { kind: 'folder', plan: 'import' }, ...sum(folders.filter(g => g.plan === 'import')) },
		{ key: 'foldersReused', icon: 'i-lucide-folder', tone: 'muted', filter: { kind: 'folder', plan: 'reuse' }, ...sum(folders.filter(g => g.plan === 'reuse')) },
		{ key: 'alreadyImported', icon: 'i-lucide-check', tone: 'muted', filter: { reason: 'already_imported', kind: 'file' }, ...sum(skipped('already_imported')) },
		{ key: 'changed', icon: 'i-lucide-file-diff', tone: 'warning', filter: { reason: 'changed_since_import' }, ...sum(skipped('changed_since_import')) },
		{ key: 'deleted', icon: 'i-lucide-trash-2', tone: 'muted', filter: { reason: 'deleted_in_library' }, ...sum(skipped('deleted_in_library')) },
		{ key: 'unsupported', icon: 'i-lucide-ban', tone: 'warning', filter: { reason: unsupportedReasons.join(',') }, ...sum(groups.filter(g => g.plan === 'skip' && g.reason !== null && unsupportedReasons.includes(g.reason))) },
		{ key: 'linkConflicts', icon: 'i-lucide-link-2-off', tone: 'warning', filter: { reason: 'link_conflict' }, ...sum(groups.filter(g => g.reason === 'link_conflict')) },
		{ key: 'linksToImport', icon: 'i-lucide-link', tone: 'default', filter: { kind: 'link', plan: 'import' }, ...sum(links.filter(g => g.plan === 'import')) },
		{ key: 'linksSkipped', icon: 'i-lucide-link-2-off', tone: 'muted', filter: { kind: 'link', plan: 'skip' }, ...sum(links.filter(g => g.plan === 'skip')) },
	]
	return result.filter(g => g.count > 0 || g.key === 'filesToImport')
}

/** What happened, grouped the way the report shows it. */
export function reportGroups(groups: ImportGroupCount[]): ImportGroup[] {
	const by = (state: string, kind?: string) => groups.filter(g => g.state === state && (!kind || g.kind === kind))
	const result: ImportGroup[] = [
		{ key: 'imported', icon: 'i-lucide-file-check', tone: 'default', filter: { state: 'imported', kind: 'file' }, ...sum(by('imported', 'file')) },
		{ key: 'importedPrivately', icon: 'i-lucide-lock', tone: 'default', filter: { state: 'imported_privately' }, ...sum(by('imported_privately')) },
		{ key: 'foldersCreated', icon: 'i-lucide-folder-plus', tone: 'default', filter: { state: 'imported', kind: 'folder' }, ...sum(by('imported', 'folder')) },
		{ key: 'foldersReused', icon: 'i-lucide-folder', tone: 'muted', filter: { state: 'reused' }, ...sum(by('reused')) },
		{ key: 'linksImported', icon: 'i-lucide-link', tone: 'default', filter: { state: 'imported', kind: 'link' }, ...sum(by('imported', 'link')) },
		{ key: 'pending', icon: 'i-lucide-clock', tone: 'muted', filter: { state: 'pending' }, ...sum(by('pending').filter(g => g.plan !== 'skip')) },
		{ key: 'skipped', icon: 'i-lucide-skip-forward', tone: 'muted', filter: { state: 'skipped' }, ...sum(by('skipped')) },
		{ key: 'failed', icon: 'i-lucide-circle-alert', tone: 'error', filter: { state: 'failed' }, ...sum(by('failed')) },
		{ key: 'canceled', icon: 'i-lucide-circle-slash', tone: 'muted', filter: { state: 'canceled' }, ...sum(by('canceled')) },
	]
	return result.filter(g => g.count > 0 || g.key === 'imported')
}

export function importProgress(groups: ImportGroupCount[]) {
	const actionable = groups.filter(g => g.plan !== 'skip')
	const total = actionable.reduce((n, g) => n + g.count, 0)
	const done = actionable.filter(g => g.state !== 'pending').reduce((n, g) => n + g.count, 0)
	return { total, done }
}

export interface ImportStorage extends Api.StorageRequest {
	type: 'local' | 's3'
	root: string
	path: string
	endpoint: string
	region: string
	bucket: string
	prefix: string
	accessKey: string
	secretKey: string
}

export function newImportStorage(roots: string[]): ImportStorage {
	return {
		type: roots.length > 0 ? 'local' : 's3',
		root: roots[0] ?? '',
		path: '',
		endpoint: '',
		region: 'auto',
		bucket: '',
		prefix: '',
		forcePathStyle: false,
		accessKey: '',
		secretKey: '',
	}
}

/** The storage settings to send, or null while required fields are empty. */
export function importStorageRequest(s: ImportStorage): ImportStorage | null {
	const trimmed: ImportStorage = {
		...s,
		path: s.path.trim(),
		endpoint: s.endpoint.trim(),
		region: s.region.trim(),
		bucket: s.bucket.trim(),
		prefix: s.prefix.trim(),
		accessKey: s.accessKey.trim(),
		secretKey: s.secretKey.trim(),
	}
	const ready = trimmed.type === 'local'
		? !!trimmed.root
		: !!trimmed.endpoint && !!trimmed.bucket && !!trimmed.accessKey && !!trimmed.secretKey
	return ready ? trimmed : null
}

export function importVisibilityItems(t: (key: string) => string) {
	return [
		{ value: 'links', label: t('imports.visibility.links'), description: t('imports.visibility.linksHelp') },
		{ value: 'shares', label: t('imports.visibility.shares'), description: t('imports.visibility.sharesHelp') },
		{ value: 'private', label: t('imports.visibility.private'), description: t('imports.visibility.privateHelp') },
	]
}
