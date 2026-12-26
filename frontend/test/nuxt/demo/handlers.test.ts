import type { Definition } from '../../../demo/mock/engine'
import { describe, expect, it, vi } from 'vitest'
import { startRunAsync } from '../../../demo/mock/engine'
import { DemoStore } from '../../../demo/mock/store'
import { demoApi, demoResponse, demoStore, fileNamed, snapshot } from './helpers'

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

	it('gives seeded PDFs a thumbnail and their text as a searchable Document text attachment', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const pdf = fileNamed(store, 'Garden plan 2027.pdf')
		const detail = (await api('GET', `/api/v1/files/${pdf.detail.id}`)).body
		expect(detail.thumbnailUrl).toMatch(new RegExp(`^/api/v1/files/${pdf.detail.id}/thumbnail`))
		const text = detail.attachments.find((a: { name: string }) => a.name === 'Document text')
		expect(text.provenance.source).toBe('processor')
		expect(detail.processing.map((p: { processor: string }) => p.processor)).toEqual(expect.arrayContaining(['avenvail.documents.text', 'avenvail.documents.pdf-thumbnail']))
		const content = await demoResponse(store, `http://localhost${text.contentUrl}`)
		expect(await content!.text()).toContain('Four raised beds')
		const listed = (await api('GET', '/api/v1/files?recursive=true&limit=100')).body.items.find((f: { id: string }) => f.id === pdf.detail.id)
		expect(listed.textUrl).toBe(text.contentUrl)
		const found = (await api('GET', `/api/v1/files?q=${encodeURIComponent('"four raised beds"')}&recursive=true&limit=100`)).body.items
		expect(found.map((f: { id: string }) => f.id)).toEqual([pdf.detail.id])
	})

	it('fills a captured Document text attachment from the seed text, keeping its id and provenance', async () => {
		const seeded = structuredClone(snapshot)
		const entry = seeded.files.find(f => f.detail.name === 'Garden plan 2027.pdf')!
		const provenance = { source: 'processor' as const, tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at: entry.detail.createdAt }
		entry.detail.attachments = [{ id: 'captured-text', name: 'Document text', kind: 'text', size: 300, contentUrl: `/api/v1/files/${entry.detail.id}/attachments/captured-text/content`, createdAt: entry.detail.createdAt, provenance }]
		const store = new DemoStore(seeded, null)
		const api = demoApi(store)
		const detail = (await api('GET', `/api/v1/files/${entry.detail.id}`)).body
		expect(detail.attachments).toEqual([expect.objectContaining({ id: 'captured-text', provenance: expect.objectContaining({ source: 'processor' }) })])
		expect(await (await demoResponse(store, `http://localhost${detail.attachments[0].contentUrl}`))!.text()).toContain('Four raised beds')
		const found = (await api('GET', `/api/v1/files?q=${encodeURIComponent('"four raised beds"')}&recursive=true&limit=100`)).body.items
		expect(found.map((f: { id: string }) => f.id)).toEqual([entry.detail.id])
	})

	it('stores an uploaded text file\'s text as Document text', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const form = new FormData()
		form.append('file', new File(['a note about lanterns'], 'lanterns.txt', { type: 'text/plain' }))
		const upload = await api('POST', '/api/v1/uploads', form)
		await vi.waitFor(() => expect(store.file(upload.body.id)!.detail.attachments.map(a => a.name)).toContain('Document text'))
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

	it('never connects to a mailbox', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const mailbox = { typeId: 'avenvail.email.imap', presetId: 'gmail', settings: { address: 'ana@example.com', password: 'real-password' } }
		expect(store.catalog.connectionTypes.items.some(t => t.id === mailbox.typeId)).toBe(true)
		expect((await api('POST', '/api/v1/connections', { ...mailbox, name: 'Mail' })).status).toBe(403)
		expect((await api('POST', '/api/v1/connections/draft/test', mailbox)).status).toBe(403)
	})

	it('previews made-up emails against the draft\'s filters', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const connection = store.state.connections.find(c => c.typeId === 'avenvail.email.imap')!
		const definition = {
			schemaVersion: 2, kind: 'library', steps: [], edges: [],
			trigger: { type: 'avenvail.core.email-received@1', settings: { connection: { id: connection.id }, folder: 'Receipts', from: ['garden.example'], attachments: 'types', attachmentTypes: ['application/pdf'] } },
		}
		const { body: workflow } = await api('POST', '/api/v1/workflows', { name: 'Receipts', definition })
		const { body } = await api('GET', `/api/v1/workflows/${workflow.id}/mail/preview`)
		expect(body.items.map((e: { matches: boolean, missed: string[] }) => [e.matches, e.missed])).toEqual([[true, []], [false, ['attachments']], [false, ['from']], [false, ['from', 'attachments']], [false, ['from', 'attachments']]])
		expect((await api('GET', `/api/v1/connections/${connection.id}/mailbox`)).body).toMatchObject({ problem: null, workflows: [] })
	})

	it('resets to the seed', async () => {
		const store = demoStore()
		const api = demoApi(store)
		await api('DELETE', `/api/v1/files/${fileNamed(store, 'Tea with lemon.jpg').detail.id}`)
		expect(store.file(fileNamed(store, 'Tea with lemon.jpg').detail.id)).toBeNull()
		await api('POST', '/__demo/reset')
		expect(store.file(fileNamed(store, 'Tea with lemon.jpg').detail.id)).not.toBeNull()
	})

	it('keeps the draft when publishing, and restores it on discard', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const id = store.state.workflows.find(w => w.published)!.workflow.id
		expect((await api('POST', `/api/v1/workflows/${id}/publish`)).status).toBe(200)
		const published = await api('GET', `/api/v1/workflows/${id}`)
		expect(published.body.draft).toEqual(published.body.published)
		const edited = structuredClone(published.body.draft)
		edited.steps = []
		edited.edges = []
		await api('PUT', `/api/v1/workflows/${id}/draft`, { definition: edited })
		expect((await api('GET', `/api/v1/workflows/${id}`)).body.workflow.draftChanged).toBe(true)
		expect((await api('POST', `/api/v1/workflows/${id}/discard`)).status).toBe(200)
		const discarded = await api('GET', `/api/v1/workflows/${id}`)
		expect(discarded.body.draft).toEqual(published.body.published)
		expect(discarded.body.workflow.draftChanged).toBe(false)
	})

	it('repairs published workflows saved without a draft by an older demo', () => {
		const saved = demoStore()
		const workflow = saved.state.workflows.find(w => w.published)!
		workflow.draft = null
		const storage = { getItem: () => JSON.stringify(saved.state), setItem: () => {}, removeItem: () => {} }
		const restored = demoStore(storage as unknown as Storage)
		expect(restored.fresh).toBe(false)
		const repaired = restored.state.workflows.find(w => w.workflow.id === workflow.workflow.id)!
		expect(repaired.draft).toEqual(repaired.published)
		expect(repaired.draft).not.toBe(repaired.published)
	})

	it('names the workflow behind fields and attachments as it is called now', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const field = store.state.fields.find(f => f.type === 'text')!
		const workflow = store.state.workflows[0]!
		const definition: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.file-uploaded@1', settings: {} },
			steps: [
				{ id: 'set', type: 'avenvail.core.set-field@1', settings: { field: { id: field.id }, value: 'Corner cafe' } },
				{ id: 'note', type: 'avenvail.core.add-attachment@1', settings: { name: 'note.txt', content: 'Paid in cash' } },
			],
			edges: [{ from: 'trigger', to: 'set' }, { from: 'set', to: 'note' }],
		}
		await startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0 }).done
		await api('PATCH', `/api/v1/workflows/${workflow.workflow.id}`, { name: 'Receipt notes' })
		const fields = await api('GET', `/api/v1/files/${file.detail.id}/fields`)
		expect(fields.body.find((f: { fieldId: string }) => f.fieldId === field.id).provenance).toMatchObject({ source: 'workflow', workflowId: workflow.workflow.id, workflowName: 'Receipt notes' })
		const attachments = await api('GET', `/api/v1/files/${file.detail.id}/attachments`)
		expect(attachments.body.find((a: { name: string }) => a.name === 'note.txt').provenance).toMatchObject({ source: 'workflow', workflowId: workflow.workflow.id, workflowName: 'Receipt notes' })
		await api('DELETE', `/api/v1/workflows/${workflow.workflow.id}`)
		const detail = await api('GET', `/api/v1/files/${file.detail.id}`)
		expect(detail.body.fields.find((f: { fieldId: string }) => f.fieldId === field.id).provenance.workflowName).toBeNull()
		expect(detail.body.attachments.find((a: { name: string }) => a.name === 'note.txt').provenance.workflowName).toBeNull()
	})
})
