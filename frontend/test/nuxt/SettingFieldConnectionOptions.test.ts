import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it, vi } from 'vitest'
import { computed, defineComponent, h, provide, ref } from 'vue'
import { AutomationsFieldsConnectionOptions, AutomationsSettingField } from '#components'
import type { SettingSchema } from '~/utils/workflow'

async function mountOptions(schema: SettingSchema, opts: { required?: boolean, initial?: unknown } = {}) {
	const value = ref<unknown>(opts.initial)
	const unsuggest = vi.fn()
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({ node: undefined, stepId: 'step', choices: [], issues: [], suggested: new Set<string>(['/pick']), readonly: false, bindable: false, settings: {}, workflowKind: 'library', sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest, touch: () => {}, update: () => {} })))
			return () => h(AutomationsSettingField, { 'schema': schema, 'name': 'pick', 'names': ['pick'], 'path': '/pick', 'required': opts.required, 'modelValue': value.value, 'onUpdate:modelValue': (v: unknown) => { value.value = v } })
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, value, unsuggest, picker: () => wrapper.findComponent(AutomationsFieldsConnectionOptions) }
}

const options = { list: 'things', connection: 'connection' }

describe('SettingField connection options', () => {
	it('clears the suggested badge and stops at the most items', async () => {
		const { value, unsuggest, picker } = await mountOptions({ 'x-type': 'string-list', 'maxItems': 2, 'x-connection-options': options } as SettingSchema)
		expect(picker().props('max')).toBe(2)

		picker().vm.$emit('update:modelValue', ['a', 'b'])
		expect(value.value).toEqual(['a', 'b'])
		expect(unsuggest).toHaveBeenCalledWith('/pick')
	})

	it('only lets optional single values be cleared, and points at the help', async () => {
		const optional = await mountOptions({ 'x-type': 'string', 'description': 'Pick one.', 'x-connection-options': options } as SettingSchema, { initial: 'a' })
		expect(optional.picker().props('clearable')).toBe(true)
		expect(optional.picker().props('describedby')).toBeTruthy()
		const required = await mountOptions({ 'x-type': 'string', 'x-connection-options': options } as SettingSchema, { required: true, initial: 'a' })
		expect(required.picker().props('clearable')).toBe(false)
	})
	it('ignores picks past the most items but still lets you remove one', async () => {
		const updates: unknown[] = []
		const wrapper = await mountSuspended(AutomationsFieldsConnectionOptions, { props: { 'options': options, 'siblings': {}, 'multiple': true, 'max': 2, 'describedby': 'help-1', 'modelValue': ['a', 'b'], 'onUpdate:modelValue': (v: unknown) => updates.push(v) } })
		const select = wrapper.findComponent({ name: 'USelectMenu' })
		select.vm.$emit('update:modelValue', ['a', 'b', 'c'])
		expect(updates).toEqual([])
		select.vm.$emit('update:modelValue', ['a'])
		expect(updates).toEqual([['a']])
		expect(wrapper.find('[aria-describedby="help-1"]').exists()).toBe(true)
	})
})
