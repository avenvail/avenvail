import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { withSetup } from './helpers'

const toast = vi.hoisted(() => ({ add: vi.fn() }))
mockNuxtImport('useToast', () => () => toast)

beforeEach(() => toast.add.mockReset())

describe('useErrorToast', () => {
	it('shows the title with the problem message of the error', async () => {
		const { result, unmount } = await withSetup(() => useErrorToast())
		result('Could not save', { data: { title: 'Name is taken' } })
		expect(toast.add).toHaveBeenCalledWith({
			title: 'Could not save',
			description: problemMessage({ data: { title: 'Name is taken' } }),
			color: 'error',
			icon: 'i-lucide-circle-alert',
		})
		unmount()
	})

	it('shows only the title without an error', async () => {
		const { result, unmount } = await withSetup(() => useErrorToast())
		result('Could not copy')
		expect(toast.add).toHaveBeenCalledWith({ title: 'Could not copy', description: undefined, color: 'error', icon: 'i-lucide-circle-alert' })
		unmount()
	})
})
