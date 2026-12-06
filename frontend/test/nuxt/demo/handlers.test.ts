import { describe, expect, it } from 'vitest'
import { demoApi, demoStore, fileNamed } from './helpers'

describe('demo API', () => {
	it('lists the seeded library', async () => {
		const api = demoApi(demoStore())
		const { status, body } = await api('GET', '/api/v1/files?recursive=true&limit=100')
		expect(status).toBe(200)
		expect(body.items.length).toBeGreaterThan(30)
	})

	it('shares a file and creates an upload request in the tab', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const share = await api('POST', `/api/v1/files/${file.detail.id}/shares`, { expiresAt: null })
		expect(share.status).toBeLessThan(300)
		expect(share.body.url).toMatch(/^https:\/\/demo\.avenvail\.dev\/s\//)
		const link = await api('POST', '/api/v1/upload-links', { title: 'Holiday photos', folderId: null, expiresAt: null })
		expect(link.status).toBeLessThan(300)
		expect((await api('GET', '/api/v1/upload-links')).body.items.some((l: { title: string }) => l.title === 'Holiday photos')).toBe(true)
	})

	it('keeps uploads in the tab', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const form = new FormData()
		form.append('file', new File(['hello'], 'hello.txt', { type: 'text/plain' }))
		const upload = await api('POST', '/api/v1/uploads', form)
		expect(upload.status).toBe(201)
		expect(store.state.files.some(f => f.detail.name === 'hello.txt')).toBe(true)
	})

	it('answers account and admin routes with "not available"', async () => {
		const api = demoApi(demoStore())
		const { status, body } = await api('POST', '/api/v1/tokens', { name: 'x' })
		expect(status).toBe(403)
		expect(body.code).toBe('demo_unavailable')
	})

	it('never takes a new connection or a changed one', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const type = store.catalog.connectionTypes.items[0]!
		expect((await api('POST', '/api/v1/connections', { typeId: type.id, name: 'Mine', settings: { apiKey: 'real-key' } })).status).toBe(403)
		expect((await api('PUT', `/api/v1/connections/${store.state.connections[0]!.id}`, { settings: { apiKey: 'real-key' } })).status).toBe(403)
		expect(JSON.stringify(store.state)).not.toContain('real-key')
	})

	it('resets to the seed', async () => {
		const store = demoStore()
		const api = demoApi(store)
		await api('DELETE', `/api/v1/files/${fileNamed(store, 'Tea with lemon.jpg').detail.id}`)
		expect(store.file(fileNamed(store, 'Tea with lemon.jpg').detail.id)).toBeNull()
		await api('POST', '/__demo/reset')
		expect(store.file(fileNamed(store, 'Tea with lemon.jpg').detail.id)).not.toBeNull()
	})
})
