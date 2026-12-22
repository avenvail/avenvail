import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, reactive } from 'vue'
import { AutomationsSettingField } from '#components'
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
	return { wrapper, values, items, choose, original: () => items().find(i => i.label === label) }
}

describe('SettingField folder', () => {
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
