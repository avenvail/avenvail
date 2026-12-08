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

	it('drops a pending search edit when the page goes away', async () => {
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

	it('lists only top-level files in All files until a search or Include subfolders widens it', async () => {
		const { filters } = await setup()
		await useRouter().replace({ query: {} })
		expect(filters.query.value).toMatchObject({ folder: 'root', recursive: undefined })
		expect(filters.filtered.value).toBe(false)

		await useRouter().replace({ query: { q: 'report' } })
		expect(filters.query.value).toMatchObject({ q: 'report', folder: undefined })

		await useRouter().replace({ query: { q: 'report', recursive: 'false' } })
		expect(filters.query.value).toMatchObject({ q: 'report', folder: 'root' })

		await useRouter().replace({ query: { recursive: 'true' } })
		expect(filters.query.value).toMatchObject({ folder: undefined, recursive: undefined })
		expect(filters.filtered.value).toBe(true)
		expect(filters.searching.value).toBe(false)
	})

	it('keeps Include subfolders in the address only when it differs from the default', async () => {
		const { filters } = await setup()
		await useRouter().replace({ query: { folder: 'f1' } })
		expect(filters.includeSubfoldersFilter.value).toBe(false)

		filters.includeSubfoldersFilter.value = true
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query.recursive).toBe('true'))
		expect(filters.query.value).toMatchObject({ folder: 'f1', recursive: true })

		filters.includeSubfoldersFilter.value = false
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query).not.toHaveProperty('recursive'))

		await useRouter().replace({ query: { folder: 'f1', q: 'report' } })
		expect(filters.includeSubfoldersFilter.value).toBe(true)
		filters.includeSubfoldersFilter.value = false
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query.recursive).toBe('false'))

		filters.clearFilters()
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query).toEqual({ folder: 'f1' }))
	})

	it('drops a turned-off Include subfolders once the search is emptied', async () => {
		const { filters } = await setup()
		await useRouter().replace({ query: { q: 'report', recursive: 'false' } })
		expect(filters.query.value).toMatchObject({ folder: 'root' })

		filters.search.value = ''
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query).toEqual({}))

		filters.search.value = 'invoice'
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query.q).toBe('invoice'))
		expect(filters.query.value).toMatchObject({ q: 'invoice', folder: undefined })
	})

	it('drops a turned-off Include subfolders when the last filter chip is removed', async () => {
		const { filters } = await setup()
		await useRouter().replace({ query: { folder: 'f1', q: 'type:image', recursive: 'false' } })
		const part = { kind: 'filter', property: 'type', key: 'type', op: ':', negated: false, values: ['image'], start: 0, length: 10 } as SearchPart
		filters.parsed.value = { q: 'type:image', parts: [part], problems: [] }

		filters.removePart(part)
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query).toEqual({ folder: 'f1' }))
		expect(filters.includeSubfolders.value).toBe(false)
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
