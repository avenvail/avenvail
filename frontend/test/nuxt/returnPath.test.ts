import { afterEach, describe, expect, it } from 'vitest'

const file = '3f2504e0-4f89-41d3-9a0c-0305e82c3301'

afterEach(() => sessionStorage.clear())

describe('return after signing in', () => {
	it('returns once to an approval page', () => {
		rememberReturnPath('/connect?client_id=a&state=b')
		expect(takeReturnPath()).toBe('/connect?client_id=a&state=b')
		expect(takeReturnPath()).toBeNull()
	})

	it('returns once to a linked file', () => {
		rememberReturnPath(`/?file=${file}`)
		expect(takeReturnPath()).toBe(`/?file=${file}`)
		expect(takeReturnPath()).toBeNull()
	})

	it.each([
		'/',
		'/?file=',
		'/?file=not-an-id',
		`/?file=${file}x`,
		`/?file=${file}&folder=${file}`,
		`/?folder=${file}`,
		`//evil.example/?file=${file}`,
		`https://evil.example/?file=${file}`,
	])('ignores the malformed link %s, remembered or stored', (path) => {
		rememberReturnPath(path)
		expect(takeReturnPath()).toBeNull()
		sessionStorage.setItem('avenvail.returnPath', path)
		expect(takeReturnPath()).toBeNull()
	})

	it('ignores other pages', () => {
		rememberReturnPath('/settings/tokens')
		rememberReturnPath('/connector')
		expect(takeReturnPath()).toBeNull()
	})
})
