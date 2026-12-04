import { expect, test as base, type BrowserContext } from '@playwright/test'

export * from '@playwright/test'

function isViolation(text: string) {
	return text.includes('Content Security Policy')
}

/**
 * Fails any test whose pages hit a Content-Security-Policy violation, in the default context
 * and in every context the test opens with `browser.newContext()` or `browser.newPage()`.
 */
export const test = base.extend<{ cspViolations: string[], cspGuard: undefined }>({
	cspViolations: async ({ browser, context }, use) => {
		const violations: string[] = []
		const watch = (watched: BrowserContext) => watched.on('console', (message) => {
			if (message.type() === 'error' && isViolation(message.text())) violations.push(message.text())
		})
		watch(context)
		const { newContext, newPage } = browser
		browser.newContext = async (...args) => {
			const created = await newContext.apply(browser, args)
			watch(created)
			return created
		}
		browser.newPage = async (...args) => {
			const created = await newPage.apply(browser, args)
			watch(created.context())
			return created
		}
		try {
			await use(violations)
		}
		finally {
			browser.newContext = newContext
			browser.newPage = newPage
		}
	},
	cspGuard: [async ({ cspViolations }, use) => {
		await use(undefined)
		expect(cspViolations, 'Content-Security-Policy violations').toEqual([])
	}, { auto: true }],
})
