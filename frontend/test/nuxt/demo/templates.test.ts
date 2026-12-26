import { describe, expect, it, vi } from 'vitest'
import { formatDate, startRunAsync } from '../../../demo/mock/engine'
import { setField } from '../../../demo/mock/library'
import { emailValues } from '../../../demo/mock/mailbox'
import { listen, parseDefinition, sendable } from '../../../demo/mock/workflows'
import { libraryTemplates, templateCatalog } from '../../../demo/mock/templates'
import { demoApi, demoStore, fileNamed } from './helpers'

describe('demo workflow templates', () => {
	it('lists exactly the templates in the workflow library', async () => {
		expect(libraryTemplates.size).toBeGreaterThanOrEqual(5)
		expect(new Set(templateCatalog.map(t => t.id))).toEqual(new Set(libraryTemplates.keys()))
		const listed = (await demoApi(demoStore())('GET', '/api/v1/workflow-templates')).body.items as { id: string }[]
		expect(listed.map(t => t.id)).toEqual(templateCatalog.map(t => t.id))
	})

	it('describes each template the way its library file does', () => {
		for (const item of templateCatalog) {
			const template = libraryTemplates.get(item.id!)!
			expect(item.name).toBe(template.name)
			expect(item.resources.map(r => r.key)).toEqual((template.resources ?? []).map(r => r.key))
		}
	})

	it('adds a library template with existing and created resources', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const ai = store.state.connections.find(c => c.typeId.startsWith('avenvail.ai.'))!
		const resources = { ai: { id: ai.id }, merchant: { create: true }, date: { create: true }, total: { create: true }, receipts: { create: true } }
		const created = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ai.receipts', resources })
		expect(created.status).toBe(201)

		const detail = (await api('GET', `/api/v1/workflows/${created.body.id}`)).body
		const steps = Object.fromEntries(detail.draft.steps.map((s: { id: string, settings: Record<string, unknown> }) => [s.id, s.settings]))
		expect(steps.detect.connection).toEqual({ id: ai.id })
		const total = store.state.fields.find(f => f.key === 'total')!
		expect(steps['set-total'].field).toEqual({ id: total.id })
		const receipts = store.liveFolders().find(f => f.name === 'Receipts' && f.parentId === null)!
		expect(steps.move.folder).toEqual({ id: receipts.id })
		expect(JSON.stringify(detail.draft)).not.toContain('"resource"')
	})

	it.each([
		['avenvail.email.save-pdf-attachments', { bills: { create: true } }, {}, { attachments: 'types' }],
		['avenvail.email.save-emails', { emails: { create: true } }, { attachments: 'without' }, { attachments: 'without' }],
	])('adds %s with a mailbox folder and leaves empty filters out', async (templateId, folder, inputs, settings) => {
		const store = demoStore()
		const mailbox = store.state.connections.find(c => c.typeId === 'avenvail.email.imap')!
		const { body } = await demoApi(store)('POST', '/api/v1/workflows/import', {
			templateId,
			resources: { mailbox: { id: mailbox.id }, ...folder },
			inputs: { 'mailbox-folder': 'Receipts', 'from': 'garden.example', 'subject': null, ...inputs },
		})
		const { draft } = (await demoApi(store)('GET', `/api/v1/workflows/${body.id}`)).body
		expect(draft.trigger.settings).toMatchObject({ connection: { id: mailbox.id }, folder: 'Receipts', from: ['garden.example'], subject: [], ...settings })
		const { run, done } = startRunAsync(store, store.state.workflows.find(w => w.workflow.id === body.id)!, parseDefinition(draft), null, { test: true, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(run.history.find(h => h.stepId === 'save')).toMatchObject({ state: 'succeeded', port: 'next' })
	})

	it.each([
		['avenvail.homeassistant.important-emails', 'email-0', { notify: 'notify.mobile_app_maya_phone' }, ['check', 'notify']],
		['avenvail.homeassistant.email-appointments', 'email-4', { calendar: 'calendar.family' }, ['check', 'extract', 'upcoming', 'has-time', 'add']],
	])('tests %s on %s to the last step', async (templateId, email, inputs, ran) => {
		const store = demoStore()
		const of = (type: string) => ({ id: store.state.connections.find(c => c.typeId.startsWith(type))!.id })
		const { body } = await demoApi(store)('POST', '/api/v1/workflows/import', {
			templateId,
			resources: { mailbox: of('avenvail.email.imap'), ai: of('avenvail.ai.'), homeassistant: of('avenvail.homeassistant.') },
			inputs: { 'mailbox-folder': 'INBOX', ...inputs },
		})
		const { draft } = (await demoApi(store)('GET', `/api/v1/workflows/${body.id}`)).body
		const trigger = emailValues(store.now(), email)!
		const { run, done } = startRunAsync(store, store.state.workflows.find(w => w.workflow.id === body.id)!, parseDefinition(draft), null, { test: true, delayMs: 0, trigger })
		await done
		expect(run.run.state, JSON.stringify(run.history.map(h => [h.stepId, h.errorCode, h.errorMessage]))).toBe('succeeded')
		expect(run.history.filter(h => h.state === 'succeeded' && h.stepId !== 'trigger').map(h => h.stepId)).toEqual(ran)
	})

	it('writes the weekday like the server', () => {
		expect(formatDate('2027-01-05T10:00:00Z', 'dddd yyyy-MM-dd', 'UTC', 2)).toBe('Tuesday 2027-01-05')
		expect(formatDate('2027-01-05T02:00:00Z', 'ddd d', 'America/Chicago', 2)).toBe('Mon 4')
	})

	it('creates a numbered field when the one with the template key cannot hold its values', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const merchant = store.state.fields.find(f => f.key === 'merchant')!
		merchant.type = 'number'
		const resources = { merchant: { create: true } }

		const created = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ai.receipts', resources })
		expect(created.status).toBe(201)
		const numbered = store.state.fields.find(f => f.key === 'merchant-2')!
		expect(numbered.type).toBe('text')
		const draft = JSON.stringify((await api('GET', `/api/v1/workflows/${created.body.id}`)).body.draft)
		expect(draft).toContain(numbered.id)
		expect(draft).not.toContain(merchant.id)

		await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ai.receipts', resources })
		expect(store.state.fields.filter(f => f.key.startsWith('merchant')).length).toBe(2)

		merchant.type = 'long-text'
		const reused = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ai.receipts', resources })
		expect(JSON.stringify((await api('GET', `/api/v1/workflows/${reused.body.id}`)).body.draft)).toContain(merchant.id)
	})

	it('leaves a resource empty when none was chosen', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const created = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ocr.searchable-images', resources: {} })
		expect(created.status).toBe(201)
		const detail = (await api('GET', `/api/v1/workflows/${created.body.id}`)).body
		expect(JSON.stringify(detail.draft)).not.toContain('"resource"')
	})

	it('refuses to leave out the folder the trigger watches, as the server does', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const tags = store.state.tags.length
		const refused = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ocr.error-screenshots', resources: { error: { create: true } } })
		expect(refused.status).toBe(400)
		expect(store.state.tags.length).toBe(tags)
		expect(refused.body).toMatchObject({ code: 'template_resource_required', args: { key: 'screenshots' } })
		expect(templateCatalog.find(t => t.id === 'avenvail.ocr.error-screenshots')!.resources.find(r => r.key === 'screenshots')!.limitsTrigger).toBe(true)
	})
})

describe('demo runs of library templates', () => {
	async function imported(store: ReturnType<typeof demoStore>, templateId: string, resources: Record<string, unknown>) {
		const api = demoApi(store)
		const created = await api('POST', '/api/v1/workflows/import', { templateId, resources })
		expect(created.status).toBe(201)
		const workflow = store.state.workflows.find(w => w.workflow.id === created.body.id)!
		return { api, workflow, definition: parseDefinition(workflow.draft!) }
	}

	it('tests the quarantine alert with an upload its file types accept', async () => {
		const store = demoStore()
		const ntfy = store.state.connections.find(c => c.typeId === 'avenvail.notifications.ntfy')!
		const { definition, workflow } = await imported(store, 'avenvail.core.notify-quarantine', { notify: { id: ntfy.id } })
		definition.trigger.settings = { mimeTypes: ['document'] }
		const { run, done } = startRunAsync(store, workflow, definition, null, { test: true, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		const settings = run.history.find(h => h.stepId === 'send')!.settings as Record<string, string>
		expect(settings.title).toBe('apartment-lease-2027.pdf is in quarantine')
		expect(settings.text).toContain('Test upload didn\'t save it: This is a test run')
		expect(settings.link).toMatch(/\/automations\/quarantine$/)
	})

	it('files a receipt when its Status field changes to Paid', async () => {
		const store = demoStore()
		const { api, workflow } = await imported(store, 'avenvail.core.file-paid-receipts', { status: { create: true }, paid: { create: true } })
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/publish`)
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/enable`)
		const stop = listen(store)
		const status = store.state.fields.find(f => f.options.includes('Paid'))!
		const paid = store.liveFolders().find(f => f.name === 'Paid receipts')!
		const file = fileNamed(store, 'Tea with lemon.jpg')
		setField(store, file, status.id, 'Paid')
		await vi.waitFor(() => expect(file.detail.folderId).toBe(paid.id), { timeout: 5000 })
		const run = store.state.runs.find(r => r.run.workflowId === workflow.workflow.id)!
		await vi.waitFor(() => expect(run.run.state).toBe('succeeded'))
		expect(run.history.find(h => h.stepId === 'is-paid')!.port).toBe('true')
		stop()
	})

	it('files a short video in Clips once its media details are read', async () => {
		const store = demoStore()
		const { api, workflow } = await imported(store, 'avenvail.media.sort-videos', { clip: { create: true }, clips: { create: true }, videos: { create: true } })
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/publish`)
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/enable`)
		const stop = listen(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		file.detail.mimeType = 'video/mp4'
		file.detail.width = 1080
		file.detail.height = 1920
		file.detail.media = { durationMs: 12_000, format: 'mp4', videoCodec: null, audioCodec: null, frameRate: null, bitrate: null, rotation: null, hasAudio: null, audioChannels: null, sampleRate: null }
		store.emit('file-uploaded', file)
		expect(store.state.runs.some(r => r.run.workflowId === workflow.workflow.id)).toBe(false)
		store.emit('file-processed', file)
		const clips = store.liveFolders().find(f => f.name === 'Clips')!
		await vi.waitFor(() => expect(file.detail.folderId).toBe(clips.id), { timeout: 5000 })
		expect(file.detail.tags.map(t => t.name)).toContain('clip')
		const run = store.state.runs.find(r => r.run.workflowId === workflow.workflow.id)!
		await vi.waitFor(() => expect(run.run.state).toBe('succeeded'))
		expect(run.history.find(h => h.stepId === 'media')!.outputs).toMatchObject({ seconds: 12, orientation: 'portrait', hasVideo: true })
		stop()
	})

	it('skips a video whose media details could not be read', async () => {
		const store = demoStore()
		const { api, workflow } = await imported(store, 'avenvail.media.sort-videos', { clip: { create: true }, clips: { create: true }, videos: { create: true } })
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/publish`)
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/enable`)
		const stop = listen(store)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		file.detail.mimeType = 'video/mp4'
		const folder = file.detail.folderId
		store.emit('file-processed', file, undefined, undefined, { failed: true, waiting: false })
		expect(store.state.runs.some(r => r.run.workflowId === workflow.workflow.id)).toBe(false)
		expect(file.detail.folderId).toBe(folder)
		stop()
	})

	it('sorts a document from the inbox under Documents by what it is', async () => {
		const store = demoStore()
		const ai = store.state.connections.find(c => c.typeId.startsWith('avenvail.ai.'))!
		const { workflow, definition } = await imported(store, 'avenvail.ai.document-inbox', { ai: { id: ai.id }, inbox: { create: true } })
		const file = fileNamed(store, 'Dishwasher manual.pdf')
		const { run, done } = startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state, JSON.stringify(run.history.map(h => [h.stepId, h.errorCode, h.errorMessage]))).toBe('succeeded')
		expect(run.history.find(h => h.stepId === 'read')!.outputs).toMatchObject({ hasText: true })
		expect(run.history.find(h => h.stepId === 'classify')!.outputs).toMatchObject({ category: 'manuals', label: 'Manuals' })
		const folder = store.liveFolders().find(f => f.id === file.detail.folderId)!
		expect(folder.name).toBe('Manuals')
		expect(store.liveFolders().find(f => f.id === folder.parentId)!.name).toBe('Documents')
	})

	it.each([
		['avenvail.ai.phone-receipts', 'receipt-hearth-bakery.png', { camera: { create: true }, receipts: { create: true }, merchant: { create: true }, date: { create: true }, total: { create: true }, check: { create: true } }],
		['avenvail.ai.bill-reminders', 'Garden plan 2027.pdf', { bills: { create: true }, payee: { create: true }, amount: { create: true }, due: { create: true } }],
		['avenvail.immich.phone-backup', 'Dog on the pier.jpg', { camera: { create: true }, photos: { create: true } }],
		['avenvail.ocr.error-screenshots', 'poster-night-market.png', { screenshots: { create: true }, error: { create: true } }],
	])('runs %s on a demo file to the end', async (templateId, name, created) => {
		const store = demoStore()
		const of = (type: string) => ({ id: store.state.connections.find(c => c.typeId.startsWith(type))!.id })
		const resources = { ai: of('avenvail.ai.'), notify: of('avenvail.notifications.'), chat: of('avenvail.notifications.'), ocr: of('avenvail.ocr.'), ...created }
		const { workflow, definition } = await imported(store, templateId, resources)
		const file = fileNamed(store, name)
		const { run, done } = startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state, JSON.stringify(run.history.map(h => [h.stepId, h.errorCode, h.errorMessage]))).toBe('succeeded')
	})

	it('never offers quarantine alerts for chosen files', async () => {
		const store = demoStore()
		const ntfy = store.state.connections.find(c => c.typeId === 'avenvail.notifications.ntfy')!
		const { api, workflow } = await imported(store, 'avenvail.core.notify-quarantine', { notify: { id: ntfy.id } })
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/publish`)
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/enable`)
		expect(workflow.workflow.enabled).toBe(true)
		const listed = (await api('GET', '/api/v1/workflows?runsOnFiles=true')).body.items as { id: string, triggerType: string }[]
		expect(listed.map(w => w.id)).not.toContain(workflow.workflow.id)
		expect(listed.length).toBeGreaterThan(0)
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const run = await api('POST', `/api/v1/workflows/${workflow.workflow.id}/runs`, { fileIds: [file.detail.id] })
		expect(run.status).toBe(409)
		expect(run.body.code).toBe('workflow_not_for_files')
	})

	it('decides from the published trigger when a workflow changes trigger', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const workflow = store.state.workflows.find(w => w.workflow.enabled && w.published && sendable(store, w))!
		const definition = parseDefinition(workflow.published!)
		definition.trigger = { type: 'avenvail.core.upload-quarantined@1', settings: {} }
		definition.steps = []
		definition.edges = []
		await api('PUT', `/api/v1/workflows/${workflow.workflow.id}/draft`, { definition })
		await api('POST', `/api/v1/workflows/${workflow.workflow.id}/publish`)
		expect(sendable(store, workflow)).toBe(false)
		const listed = (await api('GET', '/api/v1/workflows?runsOnFiles=true')).body.items as { id: string }[]
		expect(listed.map(w => w.id)).not.toContain(workflow.workflow.id)
	})
})
