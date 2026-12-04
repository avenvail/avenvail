import { describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

const methods = { password: true, code: false, passkey: true, sso: null }
const required = Object.assign(new Error('confirm'), { data: { status: 403, code: identityConfirmationRequired, args: methods } })

describe('useIdentityConfirmation', () => {
	it('runs the action once when no confirmation is needed', async () => {
		const { result, unmount } = await withSetup(() => useIdentityConfirmation())
		const action = vi.fn(async () => 'done')
		expect(await result.run(action)).toBe('done')
		expect(action).toHaveBeenCalledTimes(1)
		expect(result.pending.value).toBeNull()
		unmount()
	})

	it('asks to confirm and runs the action again once confirmed', async () => {
		const { result, unmount } = await withSetup(() => useIdentityConfirmation())
		const action = vi.fn().mockRejectedValueOnce(required).mockResolvedValueOnce('done')
		const running = result.run(action)
		await vi.waitFor(() => expect(result.pending.value?.methods).toEqual(methods))
		result.settle(true)
		expect(await running).toBe('done')
		expect(action).toHaveBeenCalledTimes(2)
		expect(result.pending.value).toBeNull()
		unmount()
	})

	it('gives up without running again when the person cancels', async () => {
		const { result, unmount } = await withSetup(() => useIdentityConfirmation())
		const action = vi.fn().mockRejectedValue(required)
		const running = result.run(action)
		await vi.waitFor(() => expect(result.pending.value).not.toBeNull())
		result.settle(false)
		expect(await running).toBeUndefined()
		expect(action).toHaveBeenCalledTimes(1)
		unmount()
	})

	it('passes other errors through', async () => {
		const { result, unmount } = await withSetup(() => useIdentityConfirmation())
		const other = Object.assign(new Error('nope'), { data: { status: 400, code: 'two_factor_code_invalid' } })
		await expect(result.run(async () => { throw other })).rejects.toBe(other)
		expect(result.pending.value).toBeNull()
		unmount()
	})

	it('checks for a recent confirmation before a redirect', async () => {
		const check = vi.mocked(Api.getIdentityConfirmation)
		check.mockResolvedValueOnce({} as never)
		const { result, unmount } = await withSetup(() => useIdentityConfirmation())
		expect(await result.ensure()).toBe(true)

		check.mockRejectedValueOnce(required)
		const ensuring = result.ensure()
		await vi.waitFor(() => expect(result.pending.value).not.toBeNull())
		result.settle(false)
		expect(await ensuring).toBe(false)
		unmount()
	})

	it('reads the methods only from a confirmation problem', () => {
		expect(confirmationMethods(required)).toEqual(methods)
		expect(confirmationMethods(new Error('x'))).toBeNull()
		expect(confirmationMethods(undefined)).toBeNull()
	})
})
