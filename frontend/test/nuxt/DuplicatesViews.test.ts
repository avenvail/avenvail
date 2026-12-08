import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it } from 'vitest'
import { DuplicatesCard, DuplicatesGroupPanel, DuplicatesTable } from '#components'
import { duplicateGroup as group } from './helpers'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

async function mount<T>(component: T, props: Record<string, unknown>) {
	const wrapper = await mountSuspended(component as Parameters<typeof mountSuspended>[0], { props, attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

describe('DuplicatesCard', () => {
	it('shows the oldest copy, the copy count and the recoverable space, and opens on click', async () => {
		const wrapper = await mount(DuplicatesCard, { group: group('a', ['a1', 'a2', 'a3'], 2048) })
		const card = wrapper.find('[data-testid="duplicate-card"]')
		expect(card.text()).toContain('a1.png')
		expect(wrapper.find('[data-testid="card-meta"]').text()).toBe('3 copies · 4.0 KiB recoverable')
		expect(wrapper.findAll('[data-testid="stack-layer"]')).toHaveLength(2)
		expect(card.attributes('aria-label')).toContain('3 copies of a1.png')
		await card.trigger('click')
		expect(wrapper.emitted('open')).toHaveLength(1)
	})
})

describe('DuplicatesTable', () => {
	it('lists one row per group and opens a group', async () => {
		const groups = [group('a', ['a1', 'a2']), group('b', ['b1', 'b2', 'b3'])]
		const wrapper = await mount(DuplicatesTable, { groups })
		const rows = wrapper.findAll('[data-testid="duplicate-row"]')
		expect(rows.map(r => r.attributes('data-sha'))).toEqual(['a', 'b'])
		await rows[1]!.trigger('click')
		expect(wrapper.emitted('open')![0]![0]).toMatchObject({ sha256: 'b' })
	})
})

describe('DuplicatesGroupPanel', () => {
	it('keeps the oldest copy by default, lets another be chosen and shows links, tags and metadata', async () => {
		const g = group('a', ['a1', 'a2', 'a3'])
		g.files[1]!.shares = 2
		g.files[1]!.tags = [{ id: 't', name: 'Receipts' }]
		g.files[2]!.fields = 1
		const holder: { wrapper?: Awaited<ReturnType<typeof mount>> } = {}
		const wrapper = holder.wrapper = await mount(DuplicatesGroupPanel, { 'group': g, 'keep': null, 'onUpdate:keep': (v: string) => holder.wrapper?.setProps({ keep: v } as never) })
		await wrapper.setProps({ keep: 'a1' } as never)
		expect(wrapper.emitted('update:keep')![0]).toEqual(['a1'])
		const rows = wrapper.findAll('[data-testid="copy-row"]')
		expect(rows[0]!.text()).toContain('Oldest')
		expect(rows[0]!.find('[data-testid="keeping-badge"]').exists()).toBe(true)
		expect(rows[1]!.find('[data-testid="copy-shared"]').text()).toContain('2 shared links')
		expect(rows[1]!.text()).toContain('Receipts')
		expect(rows[2]!.find('[data-testid="copy-metadata"]').text()).toContain('1 field')

		await rows[2]!.find('[data-testid="keep-copy"]').trigger('click')
		expect(wrapper.emitted('update:keep')!.at(-1)).toEqual(['a3'])
		await rows[1]!.find('[data-testid="trash-copy"]').trigger('click')
		expect(wrapper.emitted('trash')![0]![0]).toEqual([g.files[1]])
	})

	it('moves the kept copy to the oldest when the chosen one is gone', async () => {
		const wrapper = await mount(DuplicatesGroupPanel, { group: group('a', ['a1', 'a2', 'a3']), keep: 'a3' })
		expect(wrapper.emitted('update:keep')).toBeUndefined()
		await wrapper.setProps({ group: group('a', ['a1', 'a2']) } as never)
		expect(wrapper.emitted('update:keep')![0]).toEqual(['a1'])
	})
})
