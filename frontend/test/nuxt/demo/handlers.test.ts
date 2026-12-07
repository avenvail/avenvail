import type { Definition } from '../../../demo/mock/engine'
import { describe, expect, it } from 'vitest'
import { startRunAsync } from '../../../demo/mock/engine'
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

	it('keeps the draft when publishing or discarding, like the server', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const id = store.state.workflows.find(w => w.published)!.workflow.id
		expect((await api('POST', `/api/v1/workflows/${id}/publish`)).status).toBe(200)
		const published = await api('GET', `/api/v1/workflows/${id}`)
		expect(published.body.draft).toEqual(published.body.published)
		expect(published.body.workflow.draftChanged).toBe(false)
		expect((await api('POST', `/api/v1/workflows/${id}/discard`)).status).toBe(200)
		const discarded = await api('GET', `/api/v1/workflows/${id}`)
		expect(discarded.body.draft).toEqual(discarded.body.published)
	})

	it('names the workflow that set a field by its current name', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const field = store.state.fields[0]!
		const workflow = store.state.workflows[0]!
		const definition: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.file-uploaded@1', settings: {} },
			steps: [{ id: 'set', type: 'avenvail.core.set-field@1', settings: { field: { id: field.id }, value: field.type === 'number' ? 12 : field.type === 'choice' ? field.options[0] : 'Corner cafe' } }],
			edges: [{ from: 'trigger', to: 'set' }],
		}
		await startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0 }).done
		const fields = await api('GET', `/api/v1/files/${file.detail.id}/fields`)
		const set = fields.body.find((f: { fieldId: string }) => f.fieldId === field.id)
		expect(set.provenance).toMatchObject({ source: 'workflow', workflowId: workflow.workflow.id, workflowName: workflow.workflow.name })
		await api('DELETE', `/api/v1/workflows/${workflow.workflow.id}`)
		const detail = await api('GET', `/api/v1/files/${file.detail.id}`)
		expect(detail.body.fields.find((f: { fieldId: string }) => f.fieldId === field.id).provenance.workflowName).toBeNull()
	})
})
