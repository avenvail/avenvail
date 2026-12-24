import { mountSuspended } from '@nuxt/test-utils/runtime'
import { flushPromises } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { computed, defineComponent, h, provide, reactive } from 'vue'
import { AutomationsSettingField } from '#components'
import * as Api from '~/api/generated'
import type { SettingSchema } from '~/utils/workflow'

const folder: SettingSchema = { 'x-type': 'folder', 'x-editor': 'folder', 'x-editor-with': ['originalFolder'] }
const label = 'Same folder as the original file'

async function mountFolder(settings: Record<string, unknown>, schema = folder) {
	const values = reactive(settings)
	const update = (key: string, v: unknown) => { values[key] = v }
	const node = { type: 'test@1', settings: { properties: { folder: schema, originalFolder: { 'x-type': 'boolean', 'title': label } } } }
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({ node, stepId: 'step', choices: [], issues: [], suggested: new Set<string>(), readonly: false, bindable: false, settings: values, workflowKind: 'library', sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest: () => {}, touch: () => {}, update })))
			return () => h(AutomationsSettingField, { 'schema': schema, 'name': 'folder', 'names': ['folder'], 'path': '/folder', 'modelValue': values.folder, 'onUpdate:modelValue': (v: unknown) => update('folder', v) })
		},
	})
	const wrapper = await mountSuspended(Host)
	const menu = wrapper.getComponent({ name: 'USelectMenu' })
	const items = () => menu.props('items') as { label: string, value: string }[]
	const choose = async (value: string) => {
		menu.vm.$emit('update:modelValue', value)
		await wrapper.vm.$nextTick()
	}
	const create = (text: string) => { menu.vm.$emit('create', text) }
	return { wrapper, menu, values, items, choose, create, original: () => items().find(i => i.label === label) }
}

function pendingFolder() {
	const { promise, resolve } = Promise.withResolvers<unknown>()
	vi.mocked(Api.listFolders).mockResolvedValue({ data: { items: [] } } as never)
	vi.mocked(Api.createFolder).mockReturnValue(promise as never)
	return { resolve: () => resolve({ data: { id: 'f-slow', name: 'Slow', parentId: null } }) }
}

describe('SettingField folder', () => {
	afterEach(() => {
		vi.mocked(Api.createFolder).mockReset()
		vi.mocked(Api.listFolders).mockReset()
	})

	it('creates a typed folder inside existing ones and chooses it', async () => {
		const folders = [{ id: 'f-bills', name: 'Bills', parentId: null as string | null }]
		vi.mocked(Api.listFolders).mockImplementation((async () => ({ data: { items: [...folders] } })) as never)
		vi.mocked(Api.createFolder).mockImplementation((async ({ body }: { body: { name: string, parentId: string | null } }) => {
			const folder = { id: `f-${body.name}`, ...body }
			folders.push(folder)
			return { data: folder }
		}) as never)
		const { values, create, items } = await mountFolder({ originalFolder: true })

		create(' bills / 2026/12 ')
		await vi.waitFor(() => expect(values).toEqual({ folder: { id: 'f-12' }, originalFolder: undefined }))
		expect(vi.mocked(Api.createFolder).mock.calls.map(c => c[0].body)).toEqual([{ name: '2026', parentId: 'f-bills' }, { name: '12', parentId: 'f-2026' }])
		expect(items().map(i => i.label)).toContain('Bills / 2026 / 12')
	})

	it('finds an existing folder whose accents are written another way', async () => {
		vi.mocked(Api.listFolders).mockResolvedValue({ data: { items: [{ id: 'f-cafe', name: 'Caf\u00E9', parentId: null }] } } as never)
		await useFolders().refresh()
		const { values, create } = await mountFolder({})
		create('Cafe\u0301')
		await vi.waitFor(() => expect(values.folder).toEqual({ id: 'f-cafe' }))
		expect(Api.createFolder).not.toHaveBeenCalled()
	})

	it('locks the picker while a folder is created', async () => {
		const created = pendingFolder()
		const { menu, values, create } = await mountFolder({})
		create('Slow')
		await vi.waitFor(() => expect(Api.createFolder).toHaveBeenCalled())
		expect(menu.props('disabled')).toBe(true)
		created.resolve()
		await vi.waitFor(() => expect(values.folder).toEqual({ id: 'f-slow' }))
		await vi.waitFor(() => expect(menu.props('disabled')).toBe(false))
	})

	it('leaves the settings alone when it closes before the folder is created', async () => {
		const created = pendingFolder()
		const { wrapper, values, create } = await mountFolder({ originalFolder: true })
		create('Slow')
		await vi.waitFor(() => expect(Api.createFolder).toHaveBeenCalled())
		wrapper.unmount()
		vi.mocked(Api.listFolders).mockClear()
		created.resolve()
		await vi.waitFor(() => expect(Api.listFolders).toHaveBeenCalled())
		await flushPromises()
		expect(values).toEqual({ originalFolder: true })
	})

	it('offers the original\'s folder and clears a chosen folder', async () => {
		const { wrapper, values, choose, original } = await mountFolder({ folder: { id: 'a' } })
		await choose(original()!.value)
		expect(values).toEqual({ folder: undefined, originalFolder: true })
		expect(wrapper.get('[data-testid="folder-picker"]').text()).toContain(label)
	})

	it('drops the original\'s folder when another is chosen', async () => {
		const { values, items, choose } = await mountFolder({ originalFolder: true })
		await choose('b')
		expect(values).toEqual({ folder: { id: 'b' }, originalFolder: undefined })
		values.originalFolder = true
		await choose(items()[0]!.value)
		expect(values).toEqual({ folder: undefined, originalFolder: undefined })
	})

	it('leaves the option out where no folder already means the same, unless it is set', async () => {
		expect((await mountFolder({ replace: true })).original()).toBeUndefined()
		expect((await mountFolder({ primary: true })).original()).toBeUndefined()
		expect((await mountFolder({ replace: true, originalFolder: true })).original()).toBeDefined()
	})

	it('leaves the option out of other folder settings', async () => {
		expect((await mountFolder({}, { 'x-type': 'folder' })).original()).toBeUndefined()
	})
})
