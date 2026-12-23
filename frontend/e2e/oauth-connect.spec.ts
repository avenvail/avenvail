import { expect, test } from './base'
import { confirmIdentity, signIn } from './helpers'

const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
const headers = { 'Origin': origin, 'X-Avenvail-Request': '1' }

// The app's service worker would keep page.route from seeing the approval.
test.use({ serviceWorkers: 'block' })

test('assistants: an app that signs in with OAuth is approved on the consent page and listed as a connected app', async ({ page }) => {
	await signIn(page)
	await confirmIdentity(page)
	const before = await (await page.request.get('/api/v1/assistants')).json() as { enabled: boolean }
	expect((await page.request.put('/api/v1/assistants', { data: { enabled: true }, headers })).ok()).toBeTruthy()
	try {
		const name = `e2e app ${Date.now().toString(36)}`
		const registered = await page.request.post('/oauth/register', { data: { client_name: name, redirect_uris: ['https://app.example/callback'] } })
		expect(registered.status()).toBe(201)
		const { client_id: clientId } = await registered.json() as { client_id: string }

		// Playwright doesn't route requests that follow a redirect, so the app's page stands in for the redirect itself.
		let returned: URL | null = null
		await page.route(/\/oauth\/authorize\?.*consent_ticket=/, async (route) => {
			const response = await route.fetch({ maxRedirects: 0 })
			returned = new URL(response.headers().location!)
			await route.fulfill({ status: 200, contentType: 'text/html', body: '<p>Back in the app</p>' })
		})

		const query = new URLSearchParams({
			response_type: 'code',
			client_id: clientId,
			redirect_uri: 'https://app.example/callback',
			scope: 'files:read files:write',
			state: 'e2e-state',
			code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
			code_challenge_method: 'S256',
			resource: `${origin}/mcp`,
		})
		await page.goto(`/oauth/authorize?${query}`)
		await expect(page).toHaveURL(/\/connect\?/)
		await expect(page.getByRole('heading', { name: `Connect ${name} to Avenvail?` })).toBeVisible()
		await expect(page.getByTestId('connect-host')).toHaveText('app.example')
		await expect(page.getByTestId('connect-unverified')).toBeVisible()

		await expect(page.getByTestId('connect-scopes').getByRole('checkbox')).toHaveCount(2)
		await page.getByTestId('connect-scopes').getByText('Organise files').click()
		await page.getByTestId('connect-approve').click()
		await expect(page.getByText('Back in the app')).toBeVisible()
		expect(returned!.origin).toBe('https://app.example')
		expect(returned!.searchParams.get('state')).toBe('e2e-state')
		expect(returned!.searchParams.get('code')).toBeTruthy()

		await page.goto('/settings/assistants')
		const app = page.getByTestId('assistant-apps').getByRole('listitem').filter({ hasText: name })
		await expect(app).toContainText('Read your library')
		await expect(app).not.toContainText('Organise files')
		await app.getByRole('button', { name: 'Disconnect' }).click()
		await page.getByRole('dialog').getByRole('button', { name: 'Disconnect' }).click()
		await expect(app).toContainText('Revoked')
	}
	finally {
		await page.request.put('/api/v1/assistants', { data: { enabled: before.enabled }, headers })
	}
})
