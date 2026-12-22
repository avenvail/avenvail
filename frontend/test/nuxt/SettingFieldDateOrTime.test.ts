import { mountSuspended } from '@nuxt/test-utils/runtime'
import { CalendarDate, Time } from '@internationalized/date'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, reactive, ref } from 'vue'
import { AutomationsFieldsDateOrTime, AutomationsSettingField } from '#components'
import type { SettingSchema } from '~/utils/workflow'

const schema = { 'x-type': 'string', 'x-bindable': true, 'x-editor': 'date-or-time' } as SettingSchema

async function mountField(initial?: unknown, required = false, fieldSchema: SettingSchema = schema, incomplete?: Map<symbol, () => void>, timeZone?: string, wait = false) {
	const value = ref<unknown>(initial)
	const node = wait ? { id: 'avenvail.core.wait', settings: { properties: { until: fieldSchema } } } : undefined
	const name = wait ? 'until' : 'starts'
	const Host = defineComponent({
		setup() {
			if (incomplete) provide(incompleteInputsKey, incomplete)
			provide('workflow-field', computed(() => ({ node, stepId: 'step', choices: [], issues: [], suggested: new Set<string>(), readonly: false, bindable: true, settings: {}, workflowKind: 'library', timeZone, sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest: () => {}, touch: () => {}, update: () => {} })))
			return () => h(AutomationsSettingField, { 'schema': fieldSchema, 'required': required, name, 'names': [name], 'path': `/${name}`, 'modelValue': value.value, 'onUpdate:modelValue': (v: unknown) => { value.value = v } })
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, value }
}

type Mounted = Awaited<ReturnType<typeof mountField>>['wrapper']

const segment = (wrapper: Mounted, part: string) => wrapper.get('[data-testid="date-or-time"]').element.querySelector<HTMLElement>(`[data-reka-time-field-segment="${part}"]`)!

async function backspace(wrapper: Mounted, part: string, times = 1) {
	for (let i = 0; i < times; i++) {
		const el = segment(wrapper, part)
		el.focus()
		el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Backspace', bubbles: true }))
		await new Promise(resolve => setTimeout(resolve, 0))
		await wrapper.vm.$nextTick()
	}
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
		await backspace(wrapper, 'minute', 2)
		expect(value.value).toBe('2027-01-15T09:00')
		await backspace(wrapper, 'hour', 2)
		expect(value.value).toBe('2027-01-15')
	})

	it('gives the time its own id and clears it and an optional date with buttons', async () => {
		const { wrapper, value } = await mountField('2027-01-15T09:00')
		const ids = wrapper.findAll('[id]').map(e => e.attributes('id'))
		expect(new Set(ids).size).toBe(ids.length)
		expect(wrapper.find('input[id$="-time"]').exists()).toBe(true)
		const target = wrapper.find('label[for]').attributes('for')
		expect(target).not.toMatch(/-time$/)
		expect(wrapper.find(`#${target}`).exists()).toBe(true)

		await wrapper.find('button[aria-label="Clear the time"]').trigger('click')
		expect(value.value).toBe('2027-01-15')
		await wrapper.find('button[aria-label="Clear the date"]').trigger('click')
		expect(value.value).toBeUndefined()
	})

	it('has no clear button on a required date, and fills the date picked in the calendar', async () => {
		const { wrapper, value } = await mountField('2027-01-15', true)
		expect(wrapper.find('button[aria-label="Clear the date"]').exists()).toBe(false)
		await wrapper.find('button[aria-label="Pick a date"]').trigger('click')
		await new Promise(resolve => setTimeout(resolve, 50))
		const calendar = wrapper.findComponent({ name: 'UCalendar' })
		calendar.vm.$emit('update:modelValue', new CalendarDate(2027, 2, 1))
		expect(value.value).toBe('2027-02-01')
	})

	it('keeps a value it can\'t show as text, and a template as a template', async () => {
		const offset = await mountField('2027-01-15T09:00:00+01:00')
		expect(offset.wrapper.findComponent({ name: 'UInputDate' }).exists()).toBe(false)
		expect(offset.wrapper.find('input').element.value).toBe('2027-01-15T09:00:00+01:00')
		const template = await mountField({ template: '{{ steps.extract.dueDate }}T09:00' })
		expect(template.wrapper.findComponent(AutomationsFieldsDateOrTime).exists()).toBe(false)
	})
})

describe('SettingField exact date and time', () => {
	const instant = { 'x-type': 'date-time', 'x-bindable': true } as SettingSchema

	it('reads a Wait instant in the workflow zone and keeps edits as local clock readings', async () => {
		const { wrapper, value } = await mountField('2027-01-15T21:30:00Z', false, instant, undefined, 'Asia/Kathmandu', true)
		expect(wrapper.get('[data-testid="date-zone"]').text()).toContain('Asia/Kathmandu')
		expect(wrapper.findComponent(AutomationsFieldsDateOrTime).props('modelValue')).toBe('2027-01-16T03:15')
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(3, 45))
		expect(value.value).toBe('2027-01-16T03:45')
	})

	it('shows the earlier offset for an ambiguous Wait and preserves the offset of a saved instant', async () => {
		const { wrapper, value } = await mountField('2027-11-07T01:30', false, instant, undefined, 'America/Chicago', true)
		expect(wrapper.get('[data-testid="date-zone"]').text()).toContain('UTC−05:00')
		value.value = '2027-11-07T07:30:00Z'
		await wrapper.vm.$nextTick()
		expect(wrapper.get('[data-testid="date-zone"]').text()).toContain('UTC−06:00')
	})

	it('reads and writes a comparison date as an instant in the workflow zone, not the browser\'s', async () => {
		const { wrapper, value } = await mountField('2027-01-15T21:30:00Z', false, instant, undefined, 'Asia/Kathmandu')
		expect(wrapper.get('[data-testid="date-zone"]').text()).toContain('Asia/Kathmandu')
		expect(wrapper.findComponent(AutomationsFieldsDateOrTime).props('modelValue')).toBe('2027-01-16T03:15')
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(3, 45))
		expect(value.value).toBe('2027-01-15T22:00:00.000Z')
		value.value = '2027-01-15T09:00'
		await wrapper.vm.$nextTick()
		expect(wrapper.findComponent(AutomationsFieldsDateOrTime).props('modelValue')).toBe('2027-01-15T09:00')
	})

	it('keeps a condition\'s date when the clocks skip the new time, and asks for another', async () => {
		const incomplete = new Map<symbol, () => void>()
		const saved = '2027-03-14T14:30:00Z'
		const { wrapper, value } = await mountField(saved, false, instant, incomplete, 'America/Chicago')
		const time = () => wrapper.findComponent({ name: 'UInputTime' })
		time().vm.$emit('update:modelValue', new Time(2, 30))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe(saved)
		expect(wrapper.text()).toContain('2027-03-14 02:30 does not exist in America/Chicago')
		expect(time().props('modelValue')).toEqual(new Time(2, 30))
		expect(incomplete.size).toBe(1)

		time().vm.$emit('update:modelValue', new Time(3, 30))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-03-14T08:30:00.000Z')
		expect(wrapper.text()).not.toContain('does not exist')
		expect(incomplete.size).toBe(0)
	})

	it('lets go of a refused date when the setting turns into another type', async () => {
		const incomplete = new Map<symbol, () => void>()
		const fieldSchema = reactive({ ...instant }) as SettingSchema
		const { wrapper, value } = await mountField('2027-03-14T14:30:00Z', false, fieldSchema, incomplete, 'America/Chicago')
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(2, 30))
		await wrapper.vm.$nextTick()
		expect(incomplete.size).toBe(1)
		fieldSchema['x-type'] = 'string'
		await wrapper.vm.$nextTick()
		await wrapper.vm.$nextTick()
		expect(wrapper.text()).not.toContain('does not exist')
		expect(incomplete.size).toBe(0)
		expect(value.value).toBe('2027-03-14T14:30:00Z')
	})

	it('moves to the time when a dialog asks about a refused date', async () => {
		const incomplete = new Map<symbol, () => void>()
		const { wrapper } = await mountField('2027-03-14T14:30:00Z', false, instant, incomplete, 'America/Chicago')
		document.body.append(wrapper.element)
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(2, 30))
		await wrapper.vm.$nextTick()
		incomplete.values().next().value!()
		expect(document.activeElement).toBe(segment(wrapper, 'hour'))
		wrapper.element.remove()
	})

	it('goes back to the saved date when a refused time is changed to it', async () => {
		const { wrapper, value } = await mountField('2027-03-14T14:30:00.000Z', false, instant, undefined, 'America/Chicago')
		const time = () => wrapper.findComponent({ name: 'UInputTime' })
		time().vm.$emit('update:modelValue', new Time(2, 30))
		await wrapper.vm.$nextTick()
		time().vm.$emit('update:modelValue', new Time(9, 30))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-03-14T14:30:00.000Z')
		expect(wrapper.text()).not.toContain('does not exist')
	})

	it('keeps a condition\'s date when the browser doesn\'t know the zone', async () => {
		const saved = '2027-01-15T21:30:00Z'
		const { wrapper, value } = await mountField(saved, false, instant, undefined, 'Factory')
		const field = wrapper.findComponent(AutomationsFieldsDateOrTime)
		field.vm.$emit('update:modelValue', '2027-01-15T09:30')
		await wrapper.vm.$nextTick()
		expect(value.value).toBe(saved)
		expect(wrapper.text()).toContain('Your browser doesn\'t support the time zone Factory')
		expect(field.props('modelValue')).toBe('2027-01-15T09:30')

		field.vm.$emit('update:modelValue', '2027-01-15T22:00:00Z')
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-01-15T22:00:00Z')
		expect(wrapper.text()).not.toContain('Your browser')
		field.vm.$emit('update:modelValue', undefined)
		expect(value.value).toBeUndefined()
	})

	it('detects gaps and overlaps without assuming a one-hour change', () => {
		expect(waitInputTime('2027-10-03T02:15', 'Australia/Lord_Howe')).toEqual({ input: '2027-10-03T02:15', gap: true })
		expect(waitInputTime('2027-04-04T01:45', 'Australia/Lord_Howe').offset).toBe('UTC+11:00')
		expect(waitInputTime('2027-03-14T02:30', 'America/Chicago')).toEqual({ input: '2027-03-14T02:30', gap: true })
		expect(waitInputTime('2027-03-14T02:30', 'UTC').gap).toBe(false)
	})

	it('waits for a time before saving a date, and keeps the time required', async () => {
		const { wrapper, value } = await mountField(undefined, false, instant, undefined, 'Asia/Kathmandu')
		expect(wrapper.findComponent(AutomationsFieldsDateOrTime).exists()).toBe(true)

		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 1, 15))
		await wrapper.vm.$nextTick()
		expect(value.value).toBeUndefined()
		expect(wrapper.findComponent({ name: 'UInputTime' }).props('disabled')).toBe(false)

		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(9, 30))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-01-15T03:45:00.000Z')
		expect(wrapper.find('button[aria-label="Clear the time"]').exists()).toBe(false)
		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', undefined)
		expect(value.value).toBe('2027-01-15T03:45:00.000Z')
	})

	it('shows a saved instant in the workflow zone and keeps its time when the date changes', async () => {
		const { wrapper, value } = await mountField('2027-03-02T13:00:00Z', false, instant, undefined, 'Asia/Kathmandu')
		expect(wrapper.findComponent({ name: 'UInputTime' }).props('modelValue')).toEqual(new Time(18, 45))
		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 3, 3))
		expect(value.value).toBe('2027-03-03T13:00:00.000Z')
		await wrapper.vm.$nextTick()
		await wrapper.find('button[aria-label="Clear the date"]').trigger('click')
		expect(value.value).toBeUndefined()
	})
})

describe('SettingField date-only', () => {
	const day = { 'x-type': 'date-time', 'x-bindable': true, 'x-editor': 'date' } as SettingSchema

	it('saves the picked day with no time, so no time zone moves it', async () => {
		const { wrapper, value } = await mountField(undefined, false, day)
		expect(wrapper.findComponent({ name: 'UInputTime' }).exists()).toBe(false)
		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 1, 15))
		expect(value.value).toBe('2027-01-15')
	})

	it('shows an instant saved before as the day the step sends: its day in the workflow\'s time zone', async () => {
		const chicago = await mountField('2027-01-16T04:00:00Z', false, day, undefined, 'America/Chicago')
		expect(chicago.wrapper.findComponent({ name: 'UInputDate' }).props('modelValue')?.toString()).toBe('2027-01-15')
		const utc = await mountField('2027-01-16T04:00:00Z', false, day)
		expect(utc.wrapper.findComponent({ name: 'UInputDate' }).props('modelValue')?.toString()).toBe('2027-01-16')
	})

	it('shows a date and time saved without an offset as its own day, as the step sends it', async () => {
		const { wrapper, value } = await mountField('2027-01-16T04:00:00', false, day, undefined, 'America/Chicago')
		expect(wrapper.findComponent({ name: 'UInputDate' }).props('modelValue')?.toString()).toBe('2027-01-16')
		expect(value.value).toBe('2027-01-16T04:00:00')
	})
})

describe('SettingField incomplete exact date', () => {
	const instant = { 'x-type': 'date-time', 'x-bindable': true } as SettingSchema

	it('asks for a time when focus leaves a date without one, and lets a dialog keep it open', async () => {
		const incomplete = new Map<symbol, () => void>()
		const { wrapper, value } = await mountField(undefined, false, instant, incomplete, 'Asia/Kathmandu')
		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 1, 15))
		await wrapper.vm.$nextTick()
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(false)
		expect(incomplete.size).toBe(1)

		await wrapper.get('[data-testid="date-or-time"]').trigger('focusout', { relatedTarget: null })
		expect(wrapper.get('[data-testid="date-incomplete"]').text()).toBe('Enter a time to complete this date')
		expect(value.value).toBeUndefined()

		wrapper.findComponent({ name: 'UInputTime' }).vm.$emit('update:modelValue', new Time(9, 0))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-01-15T03:15:00.000Z')
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(false)
		expect(incomplete.size).toBe(0)
	})

	it('shows the message when a dialog asks before closing', async () => {
		const incomplete = new Map<symbol, () => void>()
		const { wrapper } = await mountField(undefined, false, instant, incomplete)
		wrapper.findComponent({ name: 'UInputDate' }).vm.$emit('update:modelValue', new CalendarDate(2027, 1, 15))
		await wrapper.vm.$nextTick()
		incomplete.values().next().value!()
		await wrapper.vm.$nextTick()
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(true)
	})
})

describe('SettingField time edited from the keyboard', () => {
	const instant = { 'x-type': 'date-time', 'x-bindable': true } as SettingSchema

	it('asks for the time when a saved time loses its minutes, and keeps the dialog open', async () => {
		const saved = instantFromLocalInput('2027-01-15T09:05')!
		const incomplete = new Map<symbol, () => void>()
		const { wrapper, value } = await mountField(saved, false, instant, incomplete)
		await backspace(wrapper, 'minute', 2)
		expect(segment(wrapper, 'minute').hasAttribute('data-placeholder')).toBe(true)
		expect(incomplete.size).toBe(1)

		await wrapper.get('[data-testid="date-or-time"]').trigger('focusout', { relatedTarget: null })
		expect(wrapper.get('[data-testid="date-incomplete"]').text()).toBe('Enter a time to complete this date')
		expect(value.value).toBe(saved)

		const minute = segment(wrapper, 'minute')
		minute.focus()
		minute.dispatchEvent(new KeyboardEvent('keydown', { key: '7', bubbles: true }))
		await new Promise(resolve => setTimeout(resolve, 0))
		await wrapper.vm.$nextTick()
		expect(value.value).toBe(instantFromLocalInput('2027-01-15T09:07'))
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(false)
		expect(incomplete.size).toBe(0)
	})

	it('keeps an optional time\'s date and asks for the rest when only part of the time is cleared', async () => {
		const incomplete = new Map<symbol, () => void>()
		const { wrapper, value } = await mountField('2027-01-15T09:05', false, schema, incomplete)
		await backspace(wrapper, 'minute', 2)
		expect(incomplete.size).toBe(1)
		await wrapper.get('[data-testid="date-or-time"]').trigger('focusout', { relatedTarget: null })
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(true)
		expect(value.value).toBe('2027-01-15T09:05')
	})

	it.each([
		['an optional', schema, '2027-01-15T09:05'],
		['a required', { 'x-type': 'date-time', 'x-bindable': true } as SettingSchema, '2027-01-15T15:05:00Z'],
	])('lets go of %s time cleared in part when the date is cleared', async (_, fieldSchema, saved) => {
		const incomplete = new Map<symbol, () => void>()
		const { wrapper, value } = await mountField(saved, false, fieldSchema, incomplete)
		await backspace(wrapper, 'minute', 2)
		expect(incomplete.size).toBe(1)
		await wrapper.get('button[aria-label="Clear the date"]').trigger('click')
		await wrapper.vm.$nextTick()
		expect(value.value).toBeUndefined()
		expect(incomplete.size).toBe(0)
		await wrapper.get('[data-testid="date-or-time"]').trigger('focusout', { relatedTarget: null })
		expect(wrapper.find('[data-testid="date-incomplete"]').exists()).toBe(false)
		expect(segment(wrapper, 'minute').hasAttribute('data-placeholder')).toBe(true)
		expect(segment(wrapper, 'hour').hasAttribute('data-placeholder')).toBe(true)
	})

	it('redraws the time when its clear button is used after part of it was cleared', async () => {
		const { wrapper, value } = await mountField('2027-01-15T09:05')
		await backspace(wrapper, 'minute', 2)
		await wrapper.get('button[aria-label="Clear the time"]').trigger('click')
		await wrapper.vm.$nextTick()
		expect(value.value).toBe('2027-01-15')
		expect(segment(wrapper, 'hour').hasAttribute('data-placeholder')).toBe(true)
		expect(segment(wrapper, 'minute').hasAttribute('data-placeholder')).toBe(true)
	})

	it('changes nothing when keys like Tab pass through an empty time', async () => {
		const changes: unknown[] = []
		const { wrapper, value } = await mountField('2027-01-15')
		const time = wrapper.findComponent(AutomationsFieldsDateOrTime)
		const hour = segment(wrapper, 'hour')
		hour.focus()
		for (const key of ['Tab', 'Shift', 'ArrowRight', 'Escape']) {
			hour.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }))
			await new Promise(resolve => setTimeout(resolve, 0))
			await wrapper.vm.$nextTick()
		}
		changes.push(...(time.emitted('update:modelValue') ?? []))
		expect(changes).toEqual([])
		expect(value.value).toBe('2027-01-15')
	})
})

describe('SettingField date-only fallbacks', () => {
	const day = { 'x-type': 'date-time', 'x-bindable': true, 'x-editor': 'date' } as SettingSchema

	it('reads a saved instant in UTC when the workflow\'s time zone isn\'t known', async () => {
		const { wrapper } = await mountField('2027-01-16T04:00:00Z', false, day, undefined, 'Not/AZone')
		expect(wrapper.findComponent({ name: 'UInputDate' }).props('modelValue')?.toString()).toBe('2027-01-16')
	})

	it('shows a value it can\'t read as text, so it can be fixed', async () => {
		const { wrapper } = await mountField('next Tuesday', false, day)
		expect(wrapper.findComponent({ name: 'UInputDate' }).exists()).toBe(false)
		expect(wrapper.find('input').element.value).toBe('next Tuesday')
	})
})
