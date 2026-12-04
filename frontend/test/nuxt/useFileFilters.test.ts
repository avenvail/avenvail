import { afterEach, describe, expect, it, vi } from 'vitest'
import { withSetup } from './helpers'

const cleanups: (() => void)[] = []

afterEach(async () => {
	for (const cleanup of cleanups.splice(0)) cleanup()
	await new Promise(resolve => setTimeout(resolve, 300))
	await useRouter().replace({ query: {} })
	localStorage.clear()
})

async function setup(tags: Record<string, string> = {}, loaded = true) {
	const tagState = { loaded: ref(loaded), byId: ref(new Map(Object.entries(tags).map(([id, name]) => [id, { name }]))) }
	const { result, unmount } = await withSetup(() => useFileFilters({ tags: tagState }))
	cleanups.push(unmount)
	return { filters: result, tags: tagState }
}

describe('useFileFilters', () => {
	it('sorts by best match while the search has words, then returns to the earlier sort', async () => {
		const { filters } = await setup()
		filters.sort.value = 'name-asc'
		await useRouter().replace({ query: { q: 'invoice' } })
		await vi.waitFor(() => expect(filters.sort.value).toBe('best'))
		expect(filters.sortOptions.value[0]!.value).toBe('best')

		await useRouter().replace({ query: { q: 'type:image' } })
		await vi.waitFor(() => expect(filters.sort.value).toBe('name-asc'))
		expect(filters.sortOptions.value.map(o => o.value)).not.toContain('best')
	})

	it('remembers the chosen sort, but never best', async () => {
		const { filters } = await setup()
		filters.sort.value = 'size-desc'
		await nextTick()
		expect(localStorage.getItem('avenvail.files.sort')).toBe('size-desc')

		await useRouter().replace({ query: { q: 'invoice' } })
		await vi.waitFor(() => expect(filters.sort.value).toBe('best'))
		expect(localStorage.getItem('avenvail.files.sort')).toBe('size-desc')
	})

	it('writes only the last of several quick search edits to the URL', async () => {
		const { filters } = await setup()
		const replace = vi.spyOn(useRouter(), 'replace')
		filters.search.value = 'a'
		await nextTick()
		filters.search.value = 'ap'
		await nextTick()
		filters.search.value = 'apple '
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query.q).toBe('apple'))
		expect(replace).toHaveBeenCalledTimes(1)
	})

	it.fails('drops a pending search edit when the page goes away (known defect: the debounce timer outlives the page)', async () => {
		const { filters } = await setup()
		filters.search.value = 'apple'
		await nextTick()
		cleanups.splice(0).forEach(cleanup => cleanup())
		await new Promise(resolve => setTimeout(resolve, 300))
		expect(useRouter().currentRoute.value.query.q).toBeUndefined()
	})

	it('builds the list query from the folder, search and subfolder switch', async () => {
		const { filters } = await setup()
		await useRouter().replace({ query: { folder: 'f1' } })
		expect(filters.query.value).toEqual({ q: undefined, sort: undefined, folder: 'f1', recursive: undefined })

		await useRouter().replace({ query: { folder: 'f1', q: 'type:image' } })
		expect(filters.query.value).toMatchObject({ q: 'type:image', folder: 'f1', recursive: true })

		const key = filters.matchKey.value
		filters.sort.value = 'oldest'
		expect(filters.matchKey.value).toBe(key)

		await useRouter().replace({ query: { folder: 'f1', q: 'type:image', recursive: 'false' } })
		expect(filters.query.value.recursive).toBeUndefined()
		expect(filters.matchKey.value).not.toBe(key)
	})

	it('turns an old tag and type link into search filters once tags have loaded', async () => {
		await useRouter().replace({ query: { tag: ['t1', 't2'], match: 'any', type: 'image', q: 'report' } })
		const { tags } = await setup({ t1: 'work', t2: 'personal' }, false)
		expect(useRouter().currentRoute.value.query.tag).toEqual(['t1', 't2'])

		tags.loaded.value = true
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query.q).toBe('report type:image tag:work,personal'))
		expect(useRouter().currentRoute.value.query).not.toHaveProperty('tag')
		expect(useRouter().currentRoute.value.query).not.toHaveProperty('type')
		expect(useRouter().currentRoute.value.query).not.toHaveProperty('match')
	})
})
