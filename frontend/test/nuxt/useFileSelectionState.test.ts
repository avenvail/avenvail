import { afterEach, describe, expect, it, vi } from 'vitest'
import { deferred, file, withSetup } from './helpers'

const cleanups: (() => void)[] = []

afterEach(async () => {
	for (const cleanup of cleanups.splice(0)) cleanup()
	await useRouter().replace({ query: {} })
})

async function setup(loaded: FileItem[], o: { hasMore?: boolean, lookup?: (ids: string[]) => Promise<Map<string, FileItem>> } = {}) {
	const files = ref(loaded)
	const generation = ref(1)
	const lookup = vi.fn(o.lookup ?? (async () => new Map<string, FileItem>()))
	const { result, unmount } = await withSetup(() => useFileSelectionState({
		files: () => files.value,
		hasMore: () => o.hasMore ?? false,
		lookup,
		generation: () => generation.value,
	}))
	cleanups.push(unmount)
	return { state: result, files, generation, lookup }
}

describe('useFileSelectionState', () => {
	it('takes a file that left the view out of the selection but keeps its inspector open', async () => {
		const { state, files } = await setup([file('a'), file('b'), file('c')])
		state.selection.only('a')
		await nextTick()

		files.value = [file('b'), file('c')]
		state.forget('a')
		expect(state.selection.size.value).toBe(0)
		expect(state.selectedId.value).toBe('a')

		state.selection.toggle('b')
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['b'])
		expect(state.selectedId.value).toBe('b')

		state.selection.toggle('c')
		files.value = [file('c')]
		state.forget('b')
		expect([...state.selection.ids.value]).toEqual(['c'])
	})

	it('closing the inspector of a file that left the view selects nothing', async () => {
		const { state, files } = await setup([file('a'), file('b')])
		state.selection.only('a')
		await nextTick()
		files.value = [file('b')]
		state.forget('a')
		await nextTick()

		state.inspectorOpen.value = false
		await nextTick()
		expect(state.selectedId.value).toBeNull()
		expect(state.selection.size.value).toBe(0)
		expect(state.inspectorOpen.value).toBe(true)
		await vi.waitFor(() => expect(useRouter().currentRoute.value.query).not.toHaveProperty('file'))
	})

	it('shows a file named in the URL that is not in the view without selecting it', async () => {
		await useRouter().replace({ query: { file: 'away' } })
		const { state, files } = await setup([])
		expect(state.selectedId.value).toBe('away')
		expect(state.selection.size.value).toBe(0)

		files.value = [file('a'), file('b')]
		await nextTick()
		expect(state.selection.size.value).toBe(0)
		state.selection.toggle('b')
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['b'])
	})

	it('selects a file named in the URL once the view loads it', async () => {
		await useRouter().replace({ query: { file: 'a' } })
		const { state, files } = await setup([])
		files.value = [file('a'), file('b')]
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['a'])
		expect(state.selectedId.value).toBe('a')
	})

	it('closing the preview of a file that left the view does not select it', async () => {
		const { state, files } = await setup([file('a'), file('b')])
		state.selection.only('a')
		await nextTick()
		files.value = [file('b')]
		state.forget('a')
		await nextTick()

		state.openPreview('a')
		await vi.waitFor(() => expect(state.previewId.value).toBe('a'))
		state.closePreview()
		await vi.waitFor(() => expect(state.previewId.value).toBeNull())
		expect(state.selection.size.value).toBe(0)
		expect(state.selectedId.value).toBe('a')

		state.selection.toggle('b')
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['b'])
	})

	it('keeps selected files that still match after a filter change, loaded or not', async () => {
		const { state, files, lookup } = await setup([file('a'), file('b'), file('c')], {
			hasMore: true,
			lookup: async ids => new Map(ids.filter(id => id === 'far').map(id => [id, file(id)])),
		})
		state.selection.replace(['a', 'b', 'far', 'gone'])

		files.value = [file('a')]
		await state.prune()

		expect(lookup).toHaveBeenCalledWith(['b', 'far', 'gone'])
		expect([...state.selection.ids.value].sort()).toEqual(['a', 'far'])
		expect(state.selectedFiles.value.map(f => f.id).sort()).toEqual(['a', 'far'])
	})

	it('keeps a lone file that no longer matches open in the inspector, unselected', async () => {
		const { state, files } = await setup([file('nested'), file('top')])
		await useRouter().replace({ query: { file: 'nested' } })
		await vi.waitFor(() => expect(state.selection.has('nested')).toBe(true))

		files.value = [file('top')]
		await state.prune()
		expect(state.selection.size.value).toBe(0)
		expect(state.selectedId.value).toBe('nested')
		await nextTick()
		expect(useRoute().query.file).toBe('nested')

		state.selection.toggle('top')
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['top'])
	})

	it('does not look up unloaded files when the whole view is loaded', async () => {
		const { state, lookup } = await setup([file('a')])
		state.selection.replace(['a', 'gone'])
		await state.prune()

		expect(lookup).not.toHaveBeenCalled()
		expect([...state.selection.ids.value]).toEqual(['a'])
	})

	it('ignores a prune whose lookup answers after the view reloaded', async () => {
		const answer = deferred<Map<string, FileItem>>()
		const { state, generation } = await setup([file('a')], { hasMore: true, lookup: () => answer.promise })
		state.selection.replace(['a', 'far'])

		const pruning = state.prune()
		generation.value++
		answer.resolve(new Map())
		await pruning

		expect([...state.selection.ids.value].sort()).toEqual(['a', 'far'])
	})

	it('keeps the selection when the lookup fails', async () => {
		const { state } = await setup([file('a')], { hasMore: true, lookup: async () => { throw new Error('offline') } })
		state.selection.replace(['a', 'far'])
		await state.prune()

		expect([...state.selection.ids.value].sort()).toEqual(['a', 'far'])
	})

	it('writes a single selection to the URL and follows the URL back', async () => {
		const { state } = await setup([file('a'), file('b')])
		const route = useRoute()

		state.selection.only('a')
		await vi.waitFor(() => expect(route.query.file).toBe('a'))

		await useRouter().replace({ query: { file: 'b' } })
		await vi.waitFor(() => expect(state.selectedId.value).toBe('b'))

		state.selection.toggle('a')
		await vi.waitFor(() => expect(route.query.file).toBeUndefined())
		expect(state.multi.value).toBe(true)
	})

	it('starts a new folder from the file named in the URL once the new list has it', async () => {
		const { state, files } = await setup([file('a'), file('b')])
		state.selection.replace(['a', 'b'])
		await useRouter().replace({ query: { file: 'b' } })

		state.reset()
		expect(state.selection.size.value).toBe(0)
		expect(state.selectedId.value).toBe('b')

		files.value = [file('b'), file('c')]
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['b'])
		expect(state.selection.anchor.value).toBe('b')
	})

	it('does not select a file from the previous folder that the new folder lacks', async () => {
		const { state, files } = await setup([file('source'), file('made')])
		state.selection.only('made')
		await nextTick()
		await useRouter().replace({ query: { file: 'source' } })
		await vi.waitFor(() => expect(state.selectedId.value).toBe('source'))

		state.reset()
		files.value = [file('top')]
		await nextTick()
		expect(state.selection.size.value).toBe(0)
		expect(state.selectedId.value).toBe('source')

		state.selection.toggle('top')
		await nextTick()
		expect([...state.selection.ids.value]).toEqual(['top'])
	})
})
