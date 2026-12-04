import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { h } from 'vue'
import { AutomationsRowTable } from '#components'

const props = { label: 'Categories', headers: ['Name', 'Description'], headerClass: 'grid-cols-3', rowClass: 'grid-cols-3', rowTestid: 'category', empty: 'No categories yet' }

describe('AutomationsRowTable', () => {
	it('renders a header and one row per item from the slot', async () => {
		const wrapper = await mountSuspended(AutomationsRowTable, {
			props: { ...props, rows: [{ name: 'Receipts' }, { name: 'Photos' }] },
			slots: { default: ({ row, index }: { row: unknown, index: number }) => h('span', { role: 'cell' }, `${index}:${(row as { name: string }).name}`) },
		})
		expect(wrapper.find('[role="table"]').attributes('aria-label')).toBe('Categories')
		expect(wrapper.find('[role="table"]').attributes('aria-rowcount')).toBe('3')
		expect(wrapper.findAll('[role="columnheader"]').map(h => h.text())).toEqual(['Name', 'Description', 'Actions'])
		expect(wrapper.findAll('[role="cell"]').map(c => c.text())).toEqual(['0:Receipts', '1:Photos'])
		expect(wrapper.find('[data-testid="category-1"]').exists()).toBe(true)
	})

	it('says when there are no rows', async () => {
		const wrapper = await mountSuspended(AutomationsRowTable, { props: { ...props, rows: [] } })
		expect(wrapper.find('[role="table"]').exists()).toBe(false)
		expect(wrapper.text()).toBe('No categories yet')
	})
})
