import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getHook = vi.mocked(Api.getWorkflowWebhook) as unknown as Fn
const createHook = vi.mocked(Api.createWorkflowWebhook) as unknown as Fn
const deleteHook = vi.mocked(Api.deleteWorkflowWebhook) as unknown as Fn

const cleanups: (() => void)[] = []

async function setup(id = ref('w1')) {
	const { result, unmount } = await withSetup(() => useWorkflowWebhook(() => id.value))
	cleanups.push(unmount)
	return { hook: result, id }
}

beforeEach(() => {
	getHook.mockReset()
	createHook.mockReset()
	deleteHook.mockReset()
	getHook.mockResolvedValue({ data: { exists: false, createdAt: null, lastUsedAt: null } })
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useWorkflowWebhook', () => {
	it('loads whether the workflow has a URL', async () => {
		const { hook } = await setup()
		await vi.waitFor(() => expect(hook.status.value).not.toBeNull())
		expect(getHook).toHaveBeenCalledWith({ path: { id: 'w1' } })
		expect(hook.status.value?.exists).toBe(false)
		expect(hook.url.value).toBeNull()
	})

	it('shows a new URL until it is deleted', async () => {
		const { hook } = await setup()
		createHook.mockResolvedValue({ data: { url: 'https://x/api/v1/hooks/secret', createdAt: '2026-12-05T00:00:00Z' } })
		deleteHook.mockResolvedValue({ data: undefined })

		expect(await hook.create()).toBe(true)
		expect(hook.url.value).toBe('https://x/api/v1/hooks/secret')
		expect(hook.status.value).toEqual({ exists: true, createdAt: '2026-12-05T00:00:00Z', lastUsedAt: null })

		expect(await hook.remove()).toBe(true)
		expect(hook.url.value).toBeNull()
		expect(hook.status.value?.exists).toBe(false)
	})

	it('forgets a shown URL when the workflow changes', async () => {
		const { hook, id } = await setup()
		createHook.mockResolvedValue({ data: { url: 'https://x/api/v1/hooks/secret', createdAt: '2026-12-05T00:00:00Z' } })
		await hook.create()

		id.value = 'w2'
		await nextTick()

		expect(hook.url.value).toBeNull()
		expect(getHook).toHaveBeenLastCalledWith({ path: { id: 'w2' } })
	})

	it('keeps the state when creating fails', async () => {
		const { hook } = await setup()
		await vi.waitFor(() => expect(hook.status.value).not.toBeNull())
		createHook.mockRejectedValue(new Error('nope'))

		expect(await hook.create()).toBe(false)
		expect(hook.url.value).toBeNull()
		expect(hook.busy.value).toBe(false)
	})
})

describe('webhook helpers', () => {
	it('reads a test body as JSON when it parses, otherwise as text', () => {
		expect(sampleValue('{ "a": 1 }')).toEqual({ a: 1 })
		expect(sampleValue('plain words')).toBe('plain words')
		expect(sampleValue('   ')).toBeUndefined()
	})

	it('builds a curl example for the URL', () => {
		expect(webhookCurl('https://x/api/v1/hooks/s')).toContain('\'https://x/api/v1/hooks/s\'')
	})
})
