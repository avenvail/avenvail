import { describe, expect, it } from 'vitest'
import { libraryTemplates, templateCatalog } from '../../../demo/mock/templates'
import { demoApi, demoStore } from './helpers'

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

	it('leaves a resource empty when none was chosen', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const created = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ocr.searchable-images', resources: {} })
		expect(created.status).toBe(201)
		const detail = (await api('GET', `/api/v1/workflows/${created.body.id}`)).body
		expect(JSON.stringify(detail.draft)).not.toContain('"resource"')
	})
})
