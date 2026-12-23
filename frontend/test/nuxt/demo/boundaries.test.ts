import type * as Api from '~/api/generated'
import type { Definition } from '../../../demo/mock/engine'
import type { DemoStore } from '../../../demo/mock/store'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { demoRealSteps, demoSettingsAccessFor, demoStorageEvent, simulatedInDemo, triggerLiveInDemo } from '~/utils/demo'
import { maxConcurrentRuns, maxRetainedRuns, startRunAsync } from '../../../demo/mock/engine'
import { maxTextBytes, textOf } from '../../../demo/mock/documents'
import { demoUploadAllowance, resumeProcessing, storeUpload } from '../../../demo/mock/library'
import { listen } from '../../../demo/mock/workflows'
import { typeOf } from '../../../demo/mock/search'
import { demoApi, demoResponse, demoStore, fileNamed, snapshot, upload } from './helpers'

const png = new Uint8Array([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0])

describe('demo file serving', () => {
	it('serves markup as an opaque, sandboxed attachment whatever type the browser claimed', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['<script>alert(1)</script>'], 'page.html', { type: 'image/png' }))
		expect(body.mimeType).toBe('text/html')
		const content = await api('GET', `/api/v1/files/${body.id}/content`)
		expect(content.headers.get('Content-Type')).toBe('application/octet-stream')
		expect(content.headers.get('Content-Disposition')).toMatch(/^attachment;/)
		expect(content.headers.get('Content-Security-Policy')).toBe('sandbox')
		expect(content.headers.get('X-Content-Type-Options')).toBe('nosniff')
		expect(content.headers.get('Cross-Origin-Resource-Policy')).toBe('same-origin')
	})

	it('gives SVG no thumbnail', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['<svg xmlns="http://www.w3.org/2000/svg"/>'], 'logo.svg', { type: 'image/svg+xml' }))
		expect(body.mimeType).toBe('image/svg+xml')
		expect(store.file(body.id)!.detail.thumbnailUrl).toBeNull()
		expect((await api('GET', `/api/v1/files/${body.id}/thumbnail`)).status).toBe(404)
	})

	it('gives a PDF a thumbnail drawn from its first page, and none when it cannot be drawn', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['%PDF-1.7\nnot really'], 'broken.pdf', { type: 'application/pdf' }))
		expect(body.mimeType).toBe('application/pdf')
		expect(store.file(body.id)!.detail.thumbnailUrl).toBe(`/api/v1/files/${body.id}/thumbnail`)
		expect((await api('GET', `/api/v1/files/${body.id}/thumbnail`)).status).toBe(404)
	})

	it('reports a PDF that cannot be read as failed processing, so complete-only workflows skip it', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const events: { failed: unknown }[] = []
		store.onLibraryEvent((event, _file, _detail, _origin, values) => {
			if (event === 'file-processed') events.push({ failed: values?.failed })
		})
		const { body } = await upload(api, new File(['%PDF-1.7\nnot really'], 'broken.pdf', { type: 'application/pdf' }))
		await vi.waitFor(() => expect(events).toEqual([{ failed: true }]))
		const file = store.file(body.id)!
		expect(file.detail.thumbnailUrl).toBeNull()
		expect(file.detail.processing.map(p => [p.processor, p.state])).toEqual(expect.arrayContaining([['avenvail.documents.pdf-thumbnail', 'failed'], ['avenvail.documents.text', 'failed']]))
		expect(file.detail.attachments).toEqual([])
	})

	it('keeps the start of a large text upload as its Document text, within the 1 MiB limit', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File([`lighthouse keeper ${'x'.repeat(2 * maxTextBytes)}`], 'big.txt', { type: 'text/plain' }))
		await vi.waitFor(() => expect(store.file(body.id)!.detail.attachments.map(a => a.name)).toContain('Document text'))
		const file = store.file(body.id)!
		const attachment = file.detail.attachments.find(a => a.name === 'Document text')!
		expect(file.attachmentTexts[attachment.id]!.text.startsWith('lighthouse keeper')).toBe(true)
		expect(attachment.size).toBeLessThanOrEqual(maxTextBytes)
		expect(file.text).toBeNull()
		expect(textOf(file)!.startsWith('lighthouse keeper')).toBe(true)
	})

	it('keeps extracted text once, as the Document text attachment', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['tide tables for the bay'], 'tides.txt', { type: 'text/plain' }))
		await vi.waitFor(() => expect(store.file(body.id)!.detail.attachments).toHaveLength(1))
		const saved = JSON.stringify(store.state.files.find(f => f.detail.id === body.id))
		expect(saved.split('tide tables for the bay')).toHaveLength(2)
		expect(fileNamed(store, 'Garden plan 2027.pdf').text).toBeNull()
	})

	it('finishes processing a file in the trash without starting workflows, so restoring it shows its text', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['canal boat hire'], 'boat.txt', { type: 'text/plain' }))
		await vi.waitFor(() => expect(store.file(body.id)!.detail.attachments).toHaveLength(1))
		const file = store.state.files.find(f => f.detail.id === body.id)!
		file.detail.attachments = []
		file.detail.processing = []
		file.text = 'canal boat hire'
		file.trashedAt = store.now()
		const events: string[] = []
		store.onLibraryEvent(event => events.push(event))
		await resumeProcessing(store)
		await vi.waitFor(() => expect(file.detail.attachments.map(a => a.name)).toEqual(['Document text']))
		expect(events).toEqual([])
	})

	it('drops resumed processing when the demo is reset while the upload is read', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['ferry to the islands'], 'islands.txt', { type: 'text/plain' }))
		await vi.waitFor(() => expect(store.file(body.id)!.detail.attachments).toHaveLength(1))
		const file = store.file(body.id)!
		file.detail.processing = []
		const events: string[] = []
		store.onLibraryEvent(event => events.push(event))
		const resumed = resumeProcessing(store)
		store.reset()
		await resumed
		await new Promise(resolve => setTimeout(resolve, 50))
		expect(events).toEqual([])
	})

	it('finishes document processing that a reload cut short', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['harbour ferry times'], 'ferry.txt', { type: 'text/plain' }))
		await vi.waitFor(() => expect(store.file(body.id)!.detail.attachments).toHaveLength(1))
		const file = store.file(body.id)!
		file.detail.attachments = []
		file.detail.processing = []
		file.text = 'harbour ferry times'
		await resumeProcessing(store)
		await vi.waitFor(() => expect(file.detail.attachments.map(a => a.name)).toEqual(['Document text']))
	})

	it('detects images from their bytes and shows them inline', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File([png], 'notes.txt', { type: 'text/plain' }))
		expect(body.mimeType).toBe('image/png')
		const content = await api('GET', `/api/v1/files/${body.id}/content`)
		expect(content.headers.get('Content-Type')).toBe('image/png')
		expect(content.headers.get('Content-Disposition')).toMatch(/^inline;/)
		const download = await api('GET', `/api/v1/files/${body.id}/content?download=1`)
		expect(download.headers.get('Content-Disposition')).toMatch(/^attachment;/)
	})

	it('counts emails as documents, reads them and only downloads them', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const read = async () => ((await api('GET', '/api/v1/processing/processors/status')).body as Api.ProcessorStatus[]).find(p => p.id === 'avenvail.documents.text')!.succeeded
		const before = await read()
		const { body } = await upload(api, new File(['Subject: Water bill\r\n\r\nDue Friday'], 'water.eml'))
		expect(body.mimeType).toBe('message/rfc822')
		expect(typeOf(body.mimeType)).toBe('document')
		expect(await read()).toBe(before + 1)
		await vi.waitFor(() => expect(fileNamed(store, 'water.eml').detail.attachments.map(a => a.name)).toEqual(['Document text']))
		const content = await api('GET', `/api/v1/files/${body.id}/content`)
		expect(content.headers.get('Content-Type')).toBe('application/octet-stream')
		expect(content.headers.get('Content-Disposition')).toMatch(/^attachment;/)
	})

	it('serves seeded files with the same headers', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		vi.stubGlobal('fetch', async () => new Response(new Blob([png])))
		const content = await demoApi(store)('GET', `/api/v1/files/${file.detail.id}/content`)
		vi.unstubAllGlobals()
		expect(content.headers.get('Content-Security-Policy')).toBe('sandbox')
		expect(content.headers.get('X-Content-Type-Options')).toBe('nosniff')
	})
})

describe('demo uploads', () => {
	it('removes the bytes when a file is deleted for good', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const { body } = await upload(api, new File(['hello'], 'hello.txt'))
		await api('DELETE', `/api/v1/files/${body.id}`)
		expect((await api('GET', `/api/v1/files/${body.id}/content`)).status).toBe(404)
		await api('DELETE', `/api/v1/trash/${body.id}`)
		const { getBlob } = await import('../../../demo/mock/blobs')
		expect(await getBlob(body.id)).toBeNull()
	})

	it('counts uploads still being stored against the allowance', async () => {
		const store = demoStore()
		store.state.instance.maxUploadBytes = demoUploadAllowance
		const half = () => {
			const file = new File([new Uint8Array(8)], 'half.bin')
			Object.defineProperty(file, 'size', { value: demoUploadAllowance / 2 + 1 })
			return file
		}
		const results = await Promise.allSettled([storeUpload(store, half(), null, null), storeUpload(store, half(), null, null)])
		expect(results.map(r => r.status).sort()).toEqual(['fulfilled', 'rejected'])
		expect((results.find(r => r.status === 'rejected') as PromiseRejectedResult).reason.code).toBe('demo_upload_allowance')
		expect(store.reservedBytes).toBe(0)
	})

	it('drops an upload that was still being stored when the demo reset', async () => {
		const store = demoStore()
		const pending = storeUpload(store, new File(['late'], 'late.txt'), null, null)
		store.reset()
		await expect(pending).rejects.toMatchObject({ code: 'demo_reset' })
		expect(store.reservedBytes).toBe(0)
		expect(store.state.files.some(f => f.detail.name === 'late.txt')).toBe(false)
	})

	it('caps the total size of uploads in a tab', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const first = await upload(api, new File(['x'], 'first.txt'))
		store.file(first.body.id)!.detail.size = demoUploadAllowance
		const second = await upload(api, new File(['y'], 'second.txt'))
		expect(second.status).toBe(413)
		expect(second.body.code).toBe('demo_upload_allowance')
	})
})

function addWorkflow(store: DemoStore, name: string, definition: Definition) {
	const workflow = structuredClone(snapshot.workflows[0]!.detail) as Api.WorkflowDetail
	workflow.workflow = { ...workflow.workflow, id: store.id(), name, enabled: true }
	workflow.published = definition as unknown as Api.JsonNode
	workflow.draft = definition as unknown as Api.JsonNode
	store.state.workflows.push(workflow)
	return workflow
}

async function settled(store: DemoStore) {
	await vi.waitFor(() => {
		if (store.state.runs.some(r => ['queued', 'running'].includes(r.run.state))) throw new Error('still running')
	}, { timeout: 15_000, interval: 50 })
}

describe('demo workflow limits', () => {
	afterEach(() => vi.useRealTimers())

	it('never starts a workflow again from its own change', async () => {
		const store = demoStore()
		store.state.workflows = []
		store.state.runs = []
		const field = store.state.fields.find(f => f.type === 'text')!
		const workflow = addWorkflow(store, 'Stamp', {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.field-changed@1', settings: { field: { id: field.id } } },
			steps: [{ id: 'set', type: 'avenvail.core.set-field@1', settings: { field: { id: field.id }, value: 'stamped' } }],
			edges: [{ from: 'trigger', to: 'set' }],
		})
		listen(store)
		const api = demoApi(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		await api('PUT', `/api/v1/files/${file.detail.id}/fields/${field.id}`, { value: 'mine' })
		await settled(store)
		expect(store.state.runs.filter(r => r.run.workflowId === workflow.workflow.id)).toHaveLength(1)
		expect(file.detail.fields.find(f => f.fieldId === field.id)?.value).toBe('stamped')

		await api('PUT', `/api/v1/files/${file.detail.id}/fields/${field.id}`, { value: 'stamped' })
		await settled(store)
		expect(store.state.runs).toHaveLength(1)
	})

	it('stops a chain of workflows at the depth limit', async () => {
		const store = demoStore()
		store.state.workflows = []
		store.state.runs = []
		const api = demoApi(store)
		const tags: string[] = []
		for (let i = 0; i < 6; i++) tags.push((await api('POST', '/api/v1/tags', { name: `chain-${i}` })).body.id)
		for (let i = 0; i < 5; i++) {
			addWorkflow(store, `Chain ${i}`, {
				schemaVersion: 1,
				kind: 'library',
				trigger: { type: 'avenvail.core.tag-added@1', settings: { tags: [{ id: tags[i] }] } },
				steps: [{ id: 'tag', type: 'avenvail.core.add-tags@1', settings: { names: [`chain-${i + 1}`] } }],
				edges: [{ from: 'trigger', to: 'tag' }],
			})
		}
		listen(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		await api('POST', `/api/v1/files/${file.detail.id}/tags`, { name: 'chain-0' })
		await settled(store)
		expect(store.state.runs).toHaveLength(4)
		expect(file.detail.tags.map(t => t.name)).not.toContain('chain-5')
	})

	it('queues runs beyond the concurrency limit and keeps a bounded history', async () => {
		const store = demoStore()
		const workflow = store.state.workflows[0]!
		const definition: Definition = { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps: [{ id: 'stop', type: 'avenvail.core.stop@1' }], edges: [{ from: 'trigger', to: 'stop' }] }
		const started = Array.from({ length: maxConcurrentRuns + 2 }, () => startRunAsync(store, workflow, definition, null, { test: false, delayMs: 20 }))
		expect(started.filter(s => s.run.run.state === 'running')).toHaveLength(maxConcurrentRuns)
		expect(started.filter(s => s.run.run.state === 'queued')).toHaveLength(2)
		await Promise.all(started.map(s => s.done))
		for (let i = 0; i < maxRetainedRuns; i++) await startRunAsync(store, workflow, definition, null, { test: false, delayMs: 0 }).done
		expect(store.state.runs.length).toBeLessThanOrEqual(maxRetainedRuns)
	})

	it('stops runs that were going when the demo reset', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const definition: Definition = { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps: [{ id: 'tag', type: 'avenvail.core.add-tags@1', settings: { names: ['after-reset'] } }], edges: [{ from: 'trigger', to: 'tag' }] }
		const started = Array.from({ length: maxConcurrentRuns + 1 }, () => startRunAsync(store, store.state.workflows[0]!, definition, file, { test: false, delayMs: 20 }))
		store.reset()
		await Promise.all(started.map(s => s.done))
		expect(store.state.tags.some(t => t.name === 'after-reset')).toBe(false)
		expect(store.state.runs.some(r => started.some(s => s.run.run.id === r.run.id))).toBe(false)
		expect(started.every(s => s.run.run.state === 'canceled')).toBe(true)
	})

	it('refuses to retry a test run', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const workflow = store.state.workflows[0]!
		const definition: Definition = { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps: [{ id: 'bad', type: 'avenvail.core.set-field@1', settings: { field: { id: 'missing' } } }], edges: [{ from: 'trigger', to: 'bad' }] }
		const { run, done } = startRunAsync(store, workflow, definition, null, { test: true, delayMs: 0 })
		await done
		expect(run.run.state).toBe('failed')
		const retry = await api('POST', `/api/v1/workflow-runs/${run.run.id}/retry`)
		expect(retry.status).toBe(409)
	})
})

describe('demo boundaries', () => {
	it('shares a file when the request has no body', async () => {
		const store = demoStore()
		const share = await demoApi(store)('POST', `/api/v1/files/${fileNamed(store, 'Tea with lemon.jpg').detail.id}/shares`)
		expect(share.status).toBe(201)
	})

	it('keeps the sample connections', async () => {
		const store = demoStore()
		const unused = store.state.connections.at(-1)!
		const removed = await demoApi(store)('DELETE', `/api/v1/connections/${unused.id}`)
		expect(removed.status).toBe(403)
		expect(store.state.connections).toContain(unused)
	})

	it('fails closed on API routes it does not know', async () => {
		const response = await demoResponse(demoStore(), 'http://localhost/api/v1/not-a-route')
		expect(response?.status).toBe(403)
	})

	it('answers only its own origin', async () => {
		expect(await demoResponse(demoStore(), 'https://advishot.com/api/v1/files')).toBeNull()
	})

	it('warns when the tab storage is full', () => {
		const storage = { getItem: () => null, setItem: () => { throw new DOMException('full', 'QuotaExceededError') }, removeItem: () => {} } as unknown as Storage
		const store = demoStore(storage)
		const events: boolean[] = []
		const listener = (e: Event) => events.push((e as CustomEvent<{ full: boolean }>).detail.full)
		window.addEventListener(demoStorageEvent, listener)
		store.save()
		window.removeEventListener(demoStorageEvent, listener)
		expect(store.storageFull).toBe(true)
		expect(events).toEqual([true])
	})
})

describe('demo capability policy', () => {
	it('names only steps that exist, and simulates every other step', () => {
		const nodes = demoStore().catalog.nodes
		for (const id of demoRealSteps) expect(nodes.some(n => n.id === id)).toBe(true)
		const simulated = nodes.filter(n => simulatedInDemo(n)).map(n => n.id)
		expect(simulated).toEqual(expect.arrayContaining(['avenvail.core.wait', 'avenvail.core.already-in-library', 'avenvail.core.save-file', 'avenvail.ai.classify', 'avenvail.core.send-webhook']))
		expect(simulatedInDemo({ id: 'avenvail.someone.new-step@1', kind: 'action' })).toBe(true)
		expect(simulatedInDemo({ id: 'avenvail.core.add-tags@1', kind: 'action' })).toBe(false)
	})

	it('never reaches the network from a simulated step', async () => {
		const store = demoStore()
		const fetch = vi.fn()
		vi.stubGlobal('fetch', fetch)
		const steps = ['avenvail.core.send-webhook@1', 'avenvail.ai.classify@1', 'avenvail.core.notify@1', 'avenvail.s3.copy@1']
		const definition: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1' },
			steps: steps.map((type, i) => ({ id: `s${i}`, type, settings: { url: 'https://example.com/hook' }, onError: 'continue' })),
			edges: steps.map((_, i) => ({ from: i ? `s${i - 1}` : 'trigger', to: `s${i}` })),
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, definition, fileNamed(store, 'Tea with lemon.jpg'), { test: false, delayMs: 0 })
		await done
		vi.unstubAllGlobals()
		expect(fetch).not.toHaveBeenCalled()
		expect(run.history.every(h => h.log?.startsWith('Simulated'))).toBe(true)
	})

	it('runs only some triggers by themselves', () => {
		expect(triggerLiveInDemo('avenvail.core.file-uploaded@1')).toBe(true)
		for (const type of ['avenvail.core.schedule@1', 'avenvail.core.webhook@1', 'avenvail.core.file-received@1']) expect(triggerLiveInDemo(type)).toBe(false)
	})

	it('shows single sign-on as off, with this site\'s redirect URI and no provider details', async () => {
		const api = demoApi(demoStore())
		const { body } = await api('GET', '/api/v1/auth/sso/configuration') as { body: Api.SsoConfiguration }
		expect(body.enabled).toBe(false)
		expect(body.callbackUrl).toMatch(/\/api\/v1\/auth\/sso\/callback$/)
		expect(body.issuer).toBeNull()
	})

	it('keeps server settings visible but out of reach', () => {
		expect(demoSettingsAccessFor('/settings/imports/new')).toBe('blocked')
		expect(demoSettingsAccessFor('/settings/security')).toBe('blocked')
		expect(demoSettingsAccessFor('/settings/users')).toBe('readonly')
		expect(demoSettingsAccessFor('/settings/authentication')).toBe('readonly')
		expect(demoSettingsAccessFor('/settings/tags')).toBeNull()
		expect(demoSettingsAccessFor('/settings')).toBeNull()
	})
})
