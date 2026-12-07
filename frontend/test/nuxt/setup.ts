import { config } from '@vue/test-utils'
import { vi } from 'vitest'

vi.mock('~/api/generated', async (original) => {
	const actual = await original<Record<string, unknown>>()
	const mocked: Record<string, unknown> = {}
	for (const [name, value] of Object.entries(actual)) mocked[name] = typeof value === 'function' ? vi.fn(() => new Promise(() => {})) : value
	mocked.getSetupStatus = vi.fn(async () => ({ data: { required: false } }))
	mocked.getMe = vi.fn(async () => { throw new Error('signed out') })
	return mocked
})

config.global.stubs.UTooltip = defineComponent({ setup: (_, { slots }) => () => slots.default?.({ open: false }) })
