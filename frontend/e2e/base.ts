import { expect, test as base, type BrowserContext, type Response } from '@playwright/test'

export * from '@playwright/test'

function isViolation(text: string) {
	return text.includes('Content Security Policy')
}

function isRefusedLiveStream(response: Response) {
	return response.status() === 429 && new URL(response.url()).pathname === '/api/v1/events'
}

/**
 * Watches the default context and every context the test opens with `browser.newContext()` or `browser.newPage()`.
 * A test fails if a page hits a Content-Security-Policy violation, or is refused a live update stream (it would only
 * see changes from the 30-second fallback poll).
 */
export const test = base.extend<{ watched: { csp: string[], live: string[] }, cspViolations: string[], liveRefusals: string[], pageGuard: undefined }>({
	watched: async ({ browser, context }, use) => {
		const found = { csp: [] as string[], live: [] as string[] }
		const watch = (watched: BrowserContext) => {
			watched.on('console', (message) => {
				if (message.type() === 'error' && isViolation(message.text())) found.csp.push(message.text())
			})
			watched.on('response', (response) => {
				if (isRefusedLiveStream(response)) found.live.push(response.url())
			})
		}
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
			await use(found)
		}
		finally {
			browser.newContext = newContext
			browser.newPage = newPage
		}
	},
	cspViolations: async ({ watched }, use) => {
		await use(watched.csp)
	},
	liveRefusals: async ({ watched }, use) => {
		await use(watched.live)
	},
	pageGuard: [async ({ cspViolations, liveRefusals }, use) => {
		await use(undefined)
		expect(cspViolations, 'Content-Security-Policy violations').toEqual([])
		expect(liveRefusals, 'Live update streams refused (429). Is Avenvail__Live__ConnectsPerMinute raised for the test server?').toEqual([])
	}, { auto: true }],
})
