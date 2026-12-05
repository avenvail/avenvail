import { afterEach, describe, expect, it, vi } from 'vitest'
import { withSetup } from './helpers'

const cleanups: (() => void)[] = []

afterEach(async () => {
	for (const cleanup of cleanups.splice(0)) cleanup()
	await useRouter().replace({ query: {} })
})

async function setup() {
	const { result, unmount } = await withSetup(() => useSharedLinkFilters())
	cleanups.push(unmount)
	return result
}

describe('useSharedLinkFilters', () => {
	it('defaults to active links, newest first, with nothing in the URL', async () => {
		const filters = await setup()
		expect(filters.query.value).toEqual({ state: 'active', q: undefined, access: undefined, expiry: undefined, file: undefined, sort: 'created' })
		expect(filters.filtered.value).toBe(false)
	})

	it('keeps filters in the URL and leaves defaults out', async () => {
		const filters = await setup()
		filters.access.value = 'password'
		await vi.waitFor(() => expect(useRoute().query.access).toBe('password'))
		filters.expiry.value = 'soon'
		await vi.waitFor(() => expect(useRoute().query.expiry).toBe('soon'))
		filters.sort.value = 'expires'
		filters.state.value = 'inactive'
		await vi.waitFor(() => expect(useRoute().query).toEqual({ access: 'password', expiry: 'soon', sort: 'expires', state: 'inactive' }))
		expect(filters.query.value).toMatchObject({ state: 'inactive', access: 'password', expiry: 'soon', sort: 'expires' })
		expect(filters.filtered.value).toBe(true)

		filters.sort.value = 'created'
		filters.state.value = 'active'
		await vi.waitFor(() => expect(useRoute().query).toEqual({ access: 'password', expiry: 'soon' }))
	})

	it('ignores unknown values in the URL', async () => {
		await useRouter().replace({ query: { state: 'gone', access: 'open', sort: 'name' } })
		const filters = await setup()
		expect(filters.query.value).toMatchObject({ state: 'active', access: undefined, sort: 'created' })
	})

	it('debounces the search into the URL and clears it with the filters', async () => {
		const filters = await setup()
		const replace = vi.spyOn(useRouter(), 'replace')
		filters.search.value = 'rep'
		await nextTick()
		filters.search.value = ' report '
		await vi.waitFor(() => expect(useRoute().query.q).toBe('report'))
		expect(replace).toHaveBeenCalledTimes(1)
		expect(filters.query.value.q).toBe('report')

		filters.expiry.value = 'never'
		filters.file.value = 'f1'
		await vi.waitFor(() => expect(useRoute().query).toMatchObject({ expiry: 'never', file: 'f1' }))
		expect(filters.query.value.file).toBe('f1')
		await filters.clearFilters()
		expect(useRoute().query).toEqual({})
		expect(filters.search.value).toBe('')
		replace.mockRestore()
	})
})
