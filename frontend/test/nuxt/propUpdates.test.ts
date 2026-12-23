import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import FileDetailPanel from '~/components/FileDetail.vue'
import FileAttachments from '~/components/files/FileAttachments.vue'
import FileFields from '~/components/files/FileFields.vue'
import WorkflowSettings from '~/components/automations/WorkflowSettings.vue'
import AppConfirmDialog from '~/components/app/ConfirmDialog.vue'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

type Mock = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const api = Api as unknown as Record<string, Mock>

beforeEach(() => {
	for (const name of ['getFile', 'listFields', 'listTags', 'clearFileField', 'deleteAttachment']) api[name]!.mockReset()
	clearNuxtState()
})

function fileDetail(patch: Partial<FileDetail> = {}) {
	return {
		id: 'f1', name: 'receipt.pdf', mimeType: 'application/pdf', size: 10, revision: 1, contentUrl: '/api/v1/files/f1/content',
		thumbnailUrl: null, processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [], createdBy: null,
		...patch,
	} as unknown as FileDetail
}

describe('FileFields', () => {
	it('hands the saved fields to the parent instead of changing the file', async () => {
		api.listFields!.mockResolvedValue({ data: [{ id: 'fd1', key: 'vendor', label: 'Vendor', type: 'text' }] })
		api.clearFileField!.mockResolvedValue({ data: [] })
		const fields = [{ fieldId: 'fd1', key: 'vendor', label: 'Vendor', type: 'text', value: 'Acme' }]
		const file = fileDetail({ fields } as Partial<FileDetail>)
		const setFields = vi.fn()
		const wrapper = await mountSuspended(FileFields, { props: { file, setFields } })
		await flushPromises()

		await wrapper.find('[aria-label="Clear Vendor"]').trigger('click')
		await flushPromises()

		expect(api.clearFileField).toHaveBeenCalledWith({ path: { fileId: 'f1', fieldId: 'fd1' } })
		expect(setFields).toHaveBeenCalledWith('f1', [])
		expect(file.fields).toBe(fields)
		wrapper.unmount()
	})
})

describe('FileAttachments', () => {
	it('asks the parent to remove the attachment instead of changing the file', async () => {
		api.deleteAttachment!.mockResolvedValue({ data: undefined })
		const attachments = [
			{ id: 'a1', name: 'Document text', kind: 'text', size: 5, createdAt: '2026-01-01T00:00:00Z', contentUrl: '/a1', provenance: { source: 'document-text' } },
			{ id: 'a2', name: 'OCR text', kind: 'text', size: 5, createdAt: '2026-01-01T00:00:00Z', contentUrl: '/a2', provenance: { source: 'ocr' } },
		]
		const file = fileDetail({ attachments } as Partial<FileDetail>)
		const removeAttachment = vi.fn()
		const wrapper = await mountSuspended(FileAttachments, { props: { file, removeAttachment } })

		await wrapper.find('[aria-label="Delete Document text"]').trigger('click')
		wrapper.findComponent(AppConfirmDialog).vm.$emit('confirm')
		await flushPromises()

		expect(api.deleteAttachment).toHaveBeenCalledWith({ path: { fileId: 'f1', id: 'a1' } })
		expect(removeAttachment).toHaveBeenCalledWith('f1', 'a1')
		expect(file.attachments).toBe(attachments)
		wrapper.unmount()
	})
})

describe('FileDetail', () => {
	const vendor = { fieldId: 'fd1', key: 'vendor', label: 'Vendor', type: 'text', value: 'Acme' }
	const attachment = { id: 'a1', name: 'Document text', kind: 'text', size: 5, createdAt: '2026-01-01T00:00:00Z', contentUrl: '/a1', provenance: { source: 'document-text' } }

	async function mount() {
		api.getFile!.mockResolvedValue({ data: fileDetail({ fields: [vendor], attachments: [attachment] } as unknown as Partial<FileDetail>) })
		api.listFields!.mockResolvedValue({ data: [{ id: 'fd1', key: 'vendor', label: 'Vendor', type: 'text' }] })
		api.listTags!.mockResolvedValue({ data: { items: [] } })
		const wrapper = await mountSuspended(FileDetailPanel, { props: { id: 'f1' } })
		await flushPromises()
		return wrapper
	}

	it('keeps a cleared field cleared when the section closes before the save finishes', async () => {
		const request = deferred<unknown>()
		api.clearFileField!.mockReturnValue(request.promise)
		const wrapper = await mount()
		await wrapper.find('[aria-label="Clear Vendor"]').trigger('click')
		await wrapper.find('[data-testid="section-fields-toggle"]').trigger('click')
		await flushPromises()
		expect(wrapper.find('[data-testid="field-fd1"]').exists()).toBe(false)

		request.resolve({ data: [] })
		await flushPromises()

		expect(wrapper.find('[data-testid="section-fields-summary"]').exists()).toBe(false)
		wrapper.unmount()
	})

	it('keeps a deleted attachment gone when the section closes before the delete finishes', async () => {
		const request = deferred<unknown>()
		api.deleteAttachment!.mockReturnValue(request.promise)
		const wrapper = await mount()
		await wrapper.find('[data-testid="section-attachments-toggle"]').trigger('click')
		await flushPromises()
		await wrapper.find('[aria-label="Delete Document text"]').trigger('click')
		wrapper.findComponent(AppConfirmDialog).vm.$emit('confirm')
		await wrapper.find('[data-testid="section-attachments-toggle"]').trigger('click')
		await flushPromises()
		expect(wrapper.find('[data-testid="file-attachments"]').exists()).toBe(false)

		request.resolve({ data: undefined })
		await flushPromises()

		expect(wrapper.find('[data-testid="section-attachments-summary"]').exists()).toBe(false)
		wrapper.unmount()
	})
	it('keeps attachments a refresh brought in while a delete was pending', async () => {
		const request = deferred<unknown>()
		api.deleteAttachment!.mockReturnValue(request.promise)
		const wrapper = await mount()
		await wrapper.find('[data-testid="section-attachments-toggle"]').trigger('click')
		await flushPromises()
		await wrapper.find('[aria-label="Delete Document text"]').trigger('click')
		wrapper.findComponent(AppConfirmDialog).vm.$emit('confirm')

		const ocr = { ...attachment, id: 'a2', name: 'OCR text', contentUrl: '/a2', provenance: { source: 'ocr' } }
		api.getFile!.mockResolvedValue({ data: fileDetail({ fields: [vendor], attachments: [attachment, ocr] } as unknown as Partial<FileDetail>) })
		await wrapper.setProps({ automation: { state: 'succeeded', running: 0, runId: 'r1' } as unknown as FileAutomationStatus })
		await flushPromises()
		request.resolve({ data: undefined })
		await flushPromises()

		const list = wrapper.find('[data-testid="file-attachments"]').text()
		expect(list).toContain('OCR text')
		expect(list).not.toContain('Document text')
		wrapper.unmount()
	})
})

describe('WorkflowSettings', () => {
	const workflow = { id: 'w1', name: 'Receipts', kind: 'library', enabled: true } as unknown as WorkflowItem

	function mount(options?: Record<string, unknown>, trigger = 'avenvail.core.manual@1') {
		const definition = { kind: 'library', trigger: { type: trigger }, steps: [], edges: [], ...(options ? { options } : {}) } as unknown as WorkflowDefinition
		return mountSuspended(WorkflowSettings, { props: { workflow, definition, issues: [], toggling: false, zone: null, inheritedZone: { id: 'UTC', source: 'fallback' } } })
	}

	it('emits the new options and leaves the definition alone', async () => {
		const wrapper = await mount()
		wrapper.find('[data-testid="option-maxConcurrentRuns"]').findComponent({ name: 'UInputNumber' }).vm.$emit('update:modelValue', 6)

		expect(wrapper.emitted('setOptions')).toEqual([[{ maxConcurrentRuns: 6 }]])
		expect(wrapper.emitted('change')).toHaveLength(1)
		expect(wrapper.props('definition').options).toBeUndefined()
		wrapper.unmount()
	})

	it('starts email workflows on minimal history and stores a choice of more', async () => {
		const wrapper = await mount(undefined, 'avenvail.core.email-received@1')
		const select = wrapper.find('[data-testid="option-history"]').findComponent({ name: 'USelect' })
		expect(select.props('modelValue')).toBe('minimal')
		select.vm.$emit('update:modelValue', 'standard')
		expect(wrapper.emitted('setOptions')).toEqual([[{ history: 'standard' }]])
		wrapper.unmount()
	})

	it('emits no options once the last one is back to its default', async () => {
		const wrapper = await mount({ maxConcurrentRuns: 6 })
		wrapper.find('[data-testid="option-maxConcurrentRuns"]').findComponent({ name: 'UInputNumber' }).vm.$emit('update:modelValue', 4)

		expect(wrapper.emitted('setOptions')).toEqual([[undefined]])
		expect(wrapper.props('definition').options).toEqual({ maxConcurrentRuns: 6 })
		wrapper.unmount()
	})
})

describe('useStepForm setOnError', () => {
	it('stores the error route on the step and leaves it out for fail', async () => {
		const step = reactive({ id: 's1', type: 'avenvail.core.add-tags@1', settings: {} }) as StepDefinition
		let changes = 0
		const { result, unmount } = await withSetup(() => useStepForm(
			{ step, node: undefined, trigger: false, choices: [], issues: [], suggested: new Set(), readonly: false, workflowKind: 'library', sourceLabel: s => s, sourceIcon: () => undefined },
			{ change: () => changes++, unsuggest: () => {}, touch: () => {} },
		))

		result.setOnError('route')
		expect(step.onError).toBe('route')
		result.setOnError('fail')
		expect('onError' in step).toBe(false)
		expect(changes).toBe(2)
		unmount()
	})
})
