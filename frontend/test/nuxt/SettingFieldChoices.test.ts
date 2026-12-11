import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { computed, defineComponent, h, provide, ref } from 'vue'
import { AutomationsSettingField } from '#components'
import type { SettingSchema } from '~/utils/workflow'

async function mountChoices(schema: SettingSchema, initial?: unknown) {
	const value = ref<unknown>(initial)
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({ node: undefined, stepId: 'step', choices: [], issues: [], suggested: new Set<string>(), readonly: false, bindable: false, settings: {}, workflowKind: 'library', sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest: () => {}, touch: () => {}, update: () => {} })))
			return () => h(AutomationsSettingField, { 'schema': schema, 'name': 'mode', 'names': ['mode'], 'path': '/mode', 'modelValue': value.value, 'onUpdate:modelValue': (v: unknown) => { value.value = v } })
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, value }
}

const radios = (wrapper: Awaited<ReturnType<typeof mountChoices>>['wrapper']) => wrapper.get('[data-testid="setting-choices"]').findAll('button[role="radio"]')

describe('SettingField choices', () => {
	afterEach(() => vi.restoreAllMocks())

	it('renders and selects choices without logging errors', async () => {
		const error = vi.spyOn(console, 'error')
		const warn = vi.spyOn(console, 'warn')
		const { wrapper, value } = await mountChoices({ 'x-type': 'string', 'x-choices': [{ value: 'move', label: 'Move' }, { value: 'copy', label: 'Copy' }] }, 'move')
		expect(radios(wrapper)[0]!.attributes('aria-checked')).toBe('true')

		await radios(wrapper)[1]!.trigger('click')
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(value.value).toBe('copy')
		expect(radios(wrapper)[1]!.attributes('aria-checked')).toBe('true')
		expect(error).not.toHaveBeenCalled()
		expect(warn).not.toHaveBeenCalled()
	})

	it('keeps non-string choice values and falls back to the default', async () => {
		const { wrapper, value } = await mountChoices({ 'x-type': 'any', 'default': { kind: 'b' }, 'x-choices': [{ value: { kind: 'a' }, label: 'A' }, { value: { kind: 'b' }, label: 'B' }, { value: 3, label: 'Three' }] })
		expect(radios(wrapper).map(r => r.attributes('aria-checked'))).toEqual(['false', 'true', 'false'])

		await radios(wrapper)[2]!.trigger('click')
		expect(value.value).toBe(3)
		await radios(wrapper)[0]!.trigger('click')
		expect(value.value).toEqual({ kind: 'a' })
	})
	it('keeps radio ids stable when a restricted choice drops out', async () => {
		const { wrapper, value } = await mountChoices({ 'x-type': 'string', 'x-choices': [{ value: 'old', label: 'Old', workflowKind: 'paste' }, { value: 'move', label: 'Move' }, { value: 'copy', label: 'Copy' }] }, 'old')
		const idsByLabel = () => Object.fromEntries(wrapper.findAll('[data-testid="setting-choices"] label[for]').map(l => [l.text(), l.attributes('for')]))
		const before = idsByLabel()
		expect(Object.keys(before)).toEqual(['Old', 'Move', 'Copy'])

		await radios(wrapper)[2]!.trigger('click')
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(value.value).toBe('copy')
		expect(idsByLabel()).toEqual({ Move: before.Move, Copy: before.Copy })
		expect(radios(wrapper).map(r => r.attributes('id'))).toEqual([before.Move, before.Copy])
		expect(radios(wrapper).map(r => r.attributes('aria-checked'))).toEqual(['false', 'true'])
	})
})
