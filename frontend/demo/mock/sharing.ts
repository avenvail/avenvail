import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import { notFound, on, Problem, query, unavailable } from './http'
import { fold } from './search'
import { activeShare, randomCode, requireFile, requireFolder, shareItem, sharedFile } from './views'

function expiry(store: DemoStore, value: string | null | undefined) {
	if (value && Date.parse(value) <= Date.now()) throw new Problem(400, 'expiry_in_past', 'The expiry time must be in the future.')
	return value ?? null
}

function newShare(store: DemoStore, options: Api.CreateShareRequest, target: Pick<Api.ShareListItem, 'kind' | 'file' | 'folder' | 'fileCount' | 'preview'>): Api.ShareListItem {
	if (options.maxDownloads !== null && options.maxDownloads !== undefined && options.maxDownloads < 1) throw new Problem(400, 'max_downloads_invalid', 'The download limit must be at least 1.')
	const base = store.state.instance.baseUrl
	const code = randomCode(43)
	const share: Api.ShareListItem = {
		id: store.id(),
		url: `${base}/s/${code}`,
		rawUrl: `${base}/s/${code}/${target.kind === 'file' ? 'raw' : 'zip'}`,
		createdAt: store.now(),
		expiresAt: expiry(store, options.expiresAt),
		revokedAt: null,
		active: true,
		hasPassword: !!options.password,
		maxDownloads: options.maxDownloads ?? null,
		downloads: 0,
		views: 0,
		lastAccessedAt: null,
		name: options.name?.trim() || null,
		empty: false,
		includeCaptions: !!options.includeCaptions && target.kind === 'file',
		...target,
	}
	store.state.shares.unshift(share)
	if (share.file) store.changed('files.changed', { fileIds: [share.file.id] })
	return share
}

function filtered(store: DemoStore, p: URLSearchParams) {
	const state = p.get('state') ?? 'all'
	const q = fold(p.get('q') ?? '')
	const soon = Date.now() + 7 * 86_400_000
	let items = store.state.shares.filter(s => !s.file || store.file(s.file.id)).map(s => ({ ...s, active: activeShare(s) }))
	if (q) items = items.filter(s => fold(`${s.name ?? ''} ${s.file?.name ?? ''} ${s.folder?.name ?? ''}`).includes(q))
	if (p.get('access') === 'password') items = items.filter(s => s.hasPassword)
	if (p.get('access') === 'public') items = items.filter(s => !s.hasPassword)
	if (p.get('expiry') === 'never') items = items.filter(s => !s.expiresAt)
	if (p.get('expiry') === 'soon') items = items.filter(s => s.active && s.expiresAt && Date.parse(s.expiresAt) < soon)
	if (p.get('file')) items = items.filter(s => s.file?.id === p.get('file'))
	if (p.get('folder')) items = items.filter(s => s.folder?.id === p.get('folder'))
	const counts = { active: items.filter(s => s.active).length, inactive: items.filter(s => !s.active).length }
	if (state === 'active') items = items.filter(s => s.active)
	if (state === 'inactive') items = items.filter(s => !s.active)
	const sort = p.get('sort')
	if (sort === 'expires') items.sort((a, b) => (a.expiresAt ?? '9999').localeCompare(b.expiresAt ?? '9999'))
	else if (sort === 'activity') items.sort((a, b) => (b.lastAccessedAt ?? '').localeCompare(a.lastAccessedAt ?? ''))
	else items.sort((a, b) => b.createdAt.localeCompare(a.createdAt))
	return { items, counts }
}

function page<T>(items: T[], p: URLSearchParams) {
	const limit = Math.min(Math.max(Number(p.get('limit') ?? 50), 1), 200)
	const start = Number(p.get('cursor') ?? 0)
	return { items: items.slice(start, start + limit), nextCursor: start + limit < items.length ? String(start + limit) : null }
}

function findShare(store: DemoStore, id: string) {
	const share = store.state.shares.find(s => s.id === id)
	if (!share) throw notFound('link')
	return share
}

function revoke(store: DemoStore, share: Api.ShareListItem) {
	if (share.revokedAt) return false
	share.revokedAt = store.now()
	share.active = false
	if (share.file) store.changed('files.changed', { fileIds: [share.file.id] })
	return true
}

export function sharingHandlers(store: DemoStore): HttpHandler[] {
	return [
		on(H.handleListShares, (info) => {
			const p = query(info)
			const { items, counts } = filtered(store, p)
			return { ...page(items, p), counts }
		}),
		on(H.handleListFileShares, ({ params }) => store.state.shares.filter(s => s.kind === 'file' && s.file?.id === requireFile(store, params.id).detail.id).map(shareItem)),
		on(H.handleShareFile, async ({ params, request }) => {
			const file = requireFile(store, params.id)
			const raw = await request.text()
			const body = raw ? JSON.parse(raw) as Api.CreateShareRequest : {}
			return shareItem(newShare(store, body, { kind: 'file', file: sharedFile(file), folder: null, fileCount: null, preview: sharedFile(file) }))
		}, 201),
		on(H.handleCreateShare, async ({ request }) => {
			const body = await request.json()
			if (body.folderId) {
				const folder = requireFolder(store, body.folderId)
				const first = store.liveFiles().find(f => f.detail.folderId === folder.id && f.detail.thumbnailUrl)
				return shareItem(newShare(store, body, { kind: 'folder', file: null, folder: { id: folder.id, name: folder.name }, fileCount: null, preview: first ? sharedFile(first) : null }))
			}
			const files = (body.fileIds ?? []).map(id => requireFile(store, id))
			if (!files.length) throw new Problem(400, 'share_target_required', 'Choose files or a folder to share.')
			if (files.length === 1) return shareItem(newShare(store, body, { kind: 'file', file: sharedFile(files[0]!), folder: null, fileCount: null, preview: sharedFile(files[0]!) }))
			return shareItem(newShare(store, body, { kind: 'files', file: null, folder: null, fileCount: files.length, preview: sharedFile(files[0]!) }))
		}, 201),
		on(H.handleUpdateShare, async ({ params, request }) => {
			const share = findShare(store, params.id)
			const body = await request.json()
			if (body.password) share.hasPassword = true
			if (body.removePassword) share.hasPassword = false
			if (body.maxDownloads !== undefined && body.maxDownloads !== null) share.maxDownloads = body.maxDownloads
			if (body.removeDownloadLimit) share.maxDownloads = null
			if (body.name !== undefined && body.name !== null) share.name = body.name.trim() || null
			if (body.includeCaptions !== undefined && body.includeCaptions !== null) share.includeCaptions = body.includeCaptions && share.kind === 'file'
			if (share.file) store.changed('files.changed', { fileIds: [share.file.id] })
			return shareItem(share)
		}),
		on(H.handleRevokeShare, ({ params }) => {
			revoke(store, findShare(store, params.id))
			return undefined
		}),
		on(H.handleRevokeShares, async ({ request }) => {
			const { ids } = await request.json()
			return { revoked: ids.filter(id => revoke(store, findShare(store, id))).length }
		}),
		on(H.handleCreateArchive, () => {
			throw unavailable()
		}),

		on(H.handleListUploadLinks, info => page([...store.state.uploadLinks].sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(l => ({ ...l, active: !l.revokedAt && (!l.expiresAt || Date.parse(l.expiresAt) > Date.now()) })), query(info))),
		on(H.handleCreateUploadLink, async ({ request }) => {
			const body = await request.json()
			if (!body.title?.trim()) throw new Problem(400, 'title_required', 'An upload request needs a title.')
			if (body.folderId) requireFolder(store, body.folderId)
			const link: Api.UploadLinkItem = {
				id: store.id(),
				url: `${store.state.instance.baseUrl}/u/${randomCode(43)}`,
				title: body.title.trim(),
				message: body.message?.trim() || null,
				folderId: body.folderId ?? null,
				createdAt: store.now(),
				expiresAt: expiry(store, body.expiresAt),
				revokedAt: null,
				maxFiles: body.maxFiles ?? null,
				maxFileBytes: body.maxFileBytes ?? null,
				maxTotalBytes: body.maxTotalBytes ?? null,
				fileTypes: body.fileTypes ?? [],
				files: 0,
				arriving: 0,
				bytes: 0,
				lastUsedAt: null,
				active: true,
			}
			store.state.uploadLinks.push(link)
			store.changed('upload-links.changed')
			return link
		}, 201),
		on(H.handleRevokeUploadLink, ({ params }) => {
			const link = store.state.uploadLinks.find(l => l.id === params.id)
			if (!link) throw notFound('upload request')
			link.revokedAt = store.now()
			link.active = false
			store.changed('upload-links.changed')
			return undefined
		}),

		on(H.handleListShortLinks, (info) => {
			const q = fold(query(info).get('q') ?? '')
			const items = [...store.state.shortLinks]
				.filter(l => !q || fold(`${l.code} ${l.target}`).includes(q))
				.sort((a, b) => b.createdAt.localeCompare(a.createdAt))
				.map(l => ({ ...l, active: !l.revokedAt && (!l.expiresAt || Date.parse(l.expiresAt) > Date.now()) }))
			return page(items, query(info))
		}),
		on(H.handleCreateShortLink, async ({ request }) => {
			const body = await request.json()
			if (!/^https?:\/\/\S+$/.test(body.url ?? '')) throw new Problem(400, 'short_link_url_invalid', 'Enter an http or https address.')
			const code = body.code?.trim() || randomCode(7)
			if (!/^[\w-]{3,64}$/.test(code)) throw new Problem(400, 'short_link_code_invalid', 'Use 3 to 64 letters, digits, - and _.')
			if (store.state.shortLinks.some(l => l.code.toLowerCase() === code.toLowerCase())) throw new Problem(409, 'short_link_code_taken', 'That ending is already in use.')
			const link: Api.ShortLinkItem = {
				id: store.id(),
				code,
				url: `${store.state.instance.baseUrl}/l/${code}`,
				target: body.url,
				createdAt: store.now(),
				expiresAt: expiry(store, body.expiresAt),
				revokedAt: null,
				clicks: 0,
				lastClickedAt: null,
				active: true,
			}
			store.state.shortLinks.push(link)
			store.changed('short-links.changed')
			return link
		}, 201),
		on(H.handleRevokeShortLink, ({ params }) => {
			const link = store.state.shortLinks.find(l => l.id === params.id)
			if (!link) throw notFound('short link')
			link.revokedAt = store.now()
			link.active = false
			store.changed('short-links.changed')
			return undefined
		}),
	]
}
