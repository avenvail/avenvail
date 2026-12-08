import { mountSuspended } from '@nuxt/test-utils/runtime'
import { flushPromises } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import DuplicatesPage from '~/pages/duplicates.vue'
import * as Api from '~/api/generated'
import { duplicateGroup } from './helpers'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const listDuplicates = vi.mocked(Api.listDuplicates) as unknown as Mock
const getDuplicateGroup = vi.mocked(Api.getDuplicateGroup) as unknown as Mock
const getInstance = vi.mocked(Api.getInstance) as unknown as Mock

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	clearNuxtData('instance')
	listDuplicates.mockReset()
	getDuplicateGroup.mockReset()
	getInstance.mockReset()
})

async function openKeepConfirmation(retentionDays: number) {
	const group = duplicateGroup('a', ['a1', 'a2', 'a3'])
	group.files[1]!.shares = 1
	listDuplicates.mockResolvedValue({ data: { items: [group], nextCursor: null, total: 1, totalExtra: 2, totalWasted: 20 } })
	getDuplicateGroup.mockResolvedValue({ data: group })
	getInstance.mockResolvedValue({ data: { trashRetentionDays: retentionDays } })
	const wrapper = await mountSuspended(DuplicatesPage, { attachTo: document.body })
	mounted.push(wrapper)
	await flushPromises()
	await wrapper.find('[data-testid="duplicate-card"]').trigger('click')
	await flushPromises()
	;(document.body.querySelector('[data-testid="keep-selected"]') as HTMLElement).click()
	await flushPromises()
	return document.body.querySelector('[role="dialog"]:last-of-type')!.textContent!
}

describe('duplicates page', () => {
	it('allows cleanup only once the group has been read again', async () => {
		const group = duplicateGroup('a', ['a1', 'a2'])
		listDuplicates.mockResolvedValue({ data: { items: [group], nextCursor: null, total: 1, totalExtra: 1, totalWasted: 10 } })
		let resolve!: (value: unknown) => void
		getDuplicateGroup.mockReturnValue(new Promise((r) => { resolve = r }))
		getInstance.mockResolvedValue({ data: { trashRetentionDays: 30 } })
		const wrapper = await mountSuspended(DuplicatesPage, { attachTo: document.body })
		mounted.push(wrapper)
		await flushPromises()
		await wrapper.find('[data-testid="duplicate-card"]').trigger('click')
		await flushPromises()
		const keep = () => document.body.querySelector('[data-testid="keep-selected"]') as HTMLButtonElement
		const trash = () => document.body.querySelector('[data-testid="trash-copy"]') as HTMLButtonElement
		expect(keep().disabled).toBe(true)
		expect(trash().disabled).toBe(true)
		resolve({ data: { ...group, review: 'fresh' } })
		await flushPromises()
		expect(keep().disabled).toBe(false)
		expect(trash().disabled).toBe(false)
	})

	it('promises recovery from the trash when the server keeps one', async () => {
		const text = await openKeepConfirmation(30)
		expect(text).toContain('Move 2 copies to the trash?')
		expect(text).toContain('Move to trash')
		expect(text).toContain('You can restore them from the trash.')
		expect(text).toContain('1 of these copies has shared links')
	})

	it('says copies are deleted for good when the server keeps no trash', async () => {
		const text = await openKeepConfirmation(0)
		expect(text).toContain('Delete 2 copies for good?')
		expect(text).toContain('can\'t be restored')
		expect(text).not.toContain('You can restore them')
	})
})
