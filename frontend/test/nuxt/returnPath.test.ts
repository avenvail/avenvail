import { afterEach, describe, expect, it } from 'vitest'

afterEach(() => sessionStorage.clear())

describe('return after signing in', () => {
	it('returns once to an approval page', () => {
		rememberReturnPath('/connect?client_id=a&state=b')
		expect(takeReturnPath()).toBe('/connect?client_id=a&state=b')
		expect(takeReturnPath()).toBeNull()
	})

	it('ignores other pages', () => {
		rememberReturnPath('/settings/tokens')
		rememberReturnPath('/connector')
		expect(takeReturnPath()).toBeNull()
	})
})
