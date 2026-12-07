import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { AutomationsTemplateDetail } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => vi.mocked(fn) as unknown as Fn
const lists = [Api.listConnections, Api.listConnectionTypes, Api.listFolders, Api.listTags, Api.listFields].map(mocked)

const template = {
	id: 'avenvail.test.archive', slug: 'archive', pluginId: 'avenvail.test', name: 'Archive old files', description: 'Moves old files.', icon: null, category: 'maintenance',
	keywords: [], capabilities: [], overview: [], kind: 'library', triggerType: 'avenvail.core.file-uploaded@1', stepTypes: [], available: true, unavailable: null, missing: [],
	resources: [], inputs: [], layout: null,
	definition: { version: 1, trigger: { id: 'trigger', type: 'avenvail.core.file-uploaded@1', settings: {} }, steps: [], edges: [] },
} as unknown as TemplateItem

afterEach(() => {
	document.body.innerHTML = ''
	for (const fn of lists) fn.mockReset()
	mocked(Api.importWorkflow).mockReset()
	mocked(Api.listWorkflowNodes).mockReset()
})

function createButton() {
	return document.body.querySelector<HTMLButtonElement>('[data-testid="template-create"]')!
}

describe('AutomationsTemplateDetail', () => {
	it('keeps Create disabled and ignores a submit until the setup has loaded', async () => {
		let release!: () => void
		const pending = new Promise<void>(resolve => release = resolve)
		const later = (data: unknown) => async () => {
			await pending
			return { data }
		}
		mocked(Api.listConnections).mockImplementation(later({ items: [] }))
		mocked(Api.listConnectionTypes).mockImplementation(later({ items: [], capabilities: [] }))
		mocked(Api.listFolders).mockImplementation(later({ items: [] }))
		mocked(Api.listTags).mockImplementation(later({ items: [] }))
		mocked(Api.listFields).mockImplementation(later([]))
		mocked(Api.listWorkflowNodes).mockResolvedValue({ data: { items: [] } })
		const wrapper = await mountSuspended(AutomationsTemplateDetail, { props: { template }, attachTo: document.body })

		expect(createButton().disabled).toBe(true)
		document.body.querySelector<HTMLFormElement>('form#template-create')!.requestSubmit()
		await new Promise(resolve => setTimeout(resolve, 20))
		expect(Api.importWorkflow).not.toHaveBeenCalled()

		release()
		await vi.waitFor(() => expect(createButton().disabled).toBe(false))
		wrapper.unmount()
	})
})

describe('step summaries in a template preview', () => {
	it('name the folders and fields the template will use', async () => {
		clearNuxtState()
		for (const fn of lists) fn.mockResolvedValue({ data: { items: [], capabilities: [] } })
		mocked(Api.listFields).mockResolvedValue({ data: [] })
		const node = (id: string) => ({ id, type: `${id}@1`, name: id, settings: { properties: {}, required: [] }, outputs: [], ports: ['next'] })
		mocked(Api.listWorkflowNodes).mockResolvedValue({ data: { items: [node('avenvail.core.set-field'), node('avenvail.core.move-to-folder')] } })
		let summaries: string[] = []
		const Probe = defineComponent({
			async setup() {
				const nodes = useWorkflowNodes()
				const { summarize } = useStepSummary()
				await nodes.load()
				const names = { total: 'Total', receipts: 'Receipts' }
				summaries = [
					summarize({ id: 'set', type: 'avenvail.core.set-field@1', settings: { field: { resource: 'total' } } }, s => s, names),
					summarize({ id: 'move', type: 'avenvail.core.move-to-folder@1', settings: { folder: { resource: 'receipts' } } }, s => s, names),
				]
				return () => h('div')
			},
		})
		await mountSuspended(Probe)
		expect(summaries).toEqual(['Total', 'To Receipts'])
	})
})
