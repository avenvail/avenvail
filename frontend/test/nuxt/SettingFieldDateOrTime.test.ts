import { mountSuspended } from '@nuxt/test-utils/runtime'
import { CalendarDate, Time } from '@internationalized/date'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, ref } from 'vue'
import { AutomationsFieldsDateOrTime, AutomationsSettingField } from '#components'
import type { SettingSchema } from '~/utils/workflow'

const schema = { 'x-type': 'string', 'x-bindable': true, 'x-editor': 'date-or-time' } as SettingSchema

async function mountField(initial?: unknown) {
	const value = ref<unknown>(initial)
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({ node: undefined, stepId: 'step', choices: [], issues: [], suggested: new Set<string>(), readonly: false, bindable: true, settings: {}, workflowKind: 'library', sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest: () => {}, touch: () => {}, update: () => {} })))
			return () => h(AutomationsSettingField, { 'schema': schema, 'name': 'starts', 'names': ['starts'], 'path': '/starts', 'modelValue': value.value, 'onUpdate:modelValue': (v: unknown) => { value.value = v } })
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, value }
}

describe('SettingField date or time', () => {
	it('picks a date, adds a time and clears it again', async () => {
		const { wrapper, value } = await mountField()
		const picker = wrapper.findComponent(AutomationsFieldsDateOrTime)
		expect(picker.exists()).toBe(true)

		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 1, 15))
		expect(value.value).toBe('2027-01-15')
		await wrapper.vm.$nextTick()
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(9, 0))
		expect(value.value).toBe('2027-01-15T09:00')
		await wrapper.vm.$nextTick()
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', undefined)
		expect(value.value).toBe('2027-01-15')
	})

	it('keeps a value it can\'t show as text, and a template as a template', async () => {
		const offset = await mountField('2027-01-15T09:00:00+01:00')
		expect(offset.wrapper.findComponent({ name: 'UInputDate' }).exists()).toBe(false)
		expect(offset.wrapper.find('input').element.value).toBe('2027-01-15T09:00:00+01:00')
		const template = await mountField({ template: '{{ steps.extract.dueDate }}T09:00' })
		expect(template.wrapper.findComponent(AutomationsFieldsDateOrTime).exists()).toBe(false)
	})
})
