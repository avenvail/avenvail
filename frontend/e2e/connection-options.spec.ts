import { createServer } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test } from './base'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
/** How the Avenvail server reaches this test's fake services: host.docker.internal when it runs in Docker. */
const fakesHost = process.env.AVENVAIL_E2E_FAKES_HOST ?? 'localhost'

/** An Immich or Paperless that only lists what it has, by path. */
async function fakeService(lists: Record<string, unknown>) {
	const server = createServer((req, res) => {
		const body = lists[new URL(req.url!, 'http://fake').pathname]
		res.writeHead(body ? 200 : 404, { 'Content-Type': 'application/json' })
		res.end(JSON.stringify(body ?? {}))
	})
	await new Promise<void>(resolve => server.listen(0, '0.0.0.0', resolve))
	const url = `http://${fakesHost}:${(server.address() as AddressInfo).port}`
	return { url, close: () => new Promise((resolve) => {
		server.close(resolve)
		server.closeAllConnections()
	}) }
}

test('an Immich template lists the albums and still takes a new name', async ({ page }) => {
	const fake = await fakeService({ '/api/albums': [{ id: 'a1', albumName: 'Holidays' }, { id: 'a2', albumName: 'Family' }] })
	try {
		const name = `Immich ${Date.now().toString(36)}`
		const created = await page.request.post('/api/v1/connections', { headers, data: { typeId: 'avenvail.immich.server', name, settings: { url: fake.url, apiKey: 'e2e-key' }, allowPrivateNetwork: true } })
		expect(created.status(), await created.text()).toBe(201)

		await page.goto('/automations/templates/send-photos-to-immich')
		await page.getByTestId('template-resource-immich').getByTestId('connection-picker').click()
		await page.getByRole('option', { name }).click()
		const album = page.getByTestId('template-input-album')
		await expect(album.getByTestId('connection-options-unlisted')).toContainText('From Avenvail')
		await page.getByRole('button', { name: /^Album/ }).click()
		await expect(page.getByRole('option', { name: 'Family' })).toBeVisible()
		await page.getByRole('option', { name: 'Holidays' }).click()
		await expect(album.getByTestId('connection-options-unlisted')).toHaveCount(0)

		await page.getByRole('button', { name: /^Album/ }).click()
		await page.getByPlaceholder('Search…').fill('Pets')
		await page.getByRole('option', { name: 'Use Pets' }).click()
		await expect(album.getByTestId('connection-options-unlisted')).toContainText('Pets')
		await page.getByTestId('template-create').click()
		await expect(page).toHaveURL(/\/automations\/[0-9a-f-]{36}/)
		const id = new URL(page.url()).pathname.split('/').pop()
		const { draft } = await (await page.request.get(`/api/v1/workflows/${id}`)).json() as { draft: { steps: { type: string, settings: Record<string, unknown> }[] } }
		expect(draft.steps.find(s => s.type === 'avenvail.immich.upload@1')!.settings.album).toBe('Pets')
	}
	finally {
		await fake.close()
	}
})

test('Send to Paperless lists the correspondents, document types and tags', async ({ page }) => {
	const names = (...values: string[]) => ({ next: null, results: values.map((name, id) => ({ id, name })) })
	const fake = await fakeService({ '/api/tags/': names('house', 'taxes'), '/api/correspondents/': names('City Power'), '/api/document_types/': names('Invoice') })
	try {
		const run = Date.now().toString(36)
		const connection = await page.request.post('/api/v1/connections', { headers, data: { typeId: 'avenvail.paperless.server', name: `Paperless ${run}`, settings: { url: fake.url, token: 'e2e-token' }, allowPrivateNetwork: true } })
		expect(connection.status(), await connection.text()).toBe(201)
		const steps = [{ id: 'send', type: 'avenvail.paperless.send@1', settings: { connection: { id: (await connection.json()).id } } }]
		const created = await page.request.post('/api/v1/workflows', { headers, data: { name: `e2e-${run}-paperless`, definition: { schemaVersion: 2, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps, edges: [{ from: 'trigger', to: 'send' }] } } })
		expect(created.status()).toBe(201)
		const id = (await created.json()).id as string

		await page.goto(`/automations/${id}`)
		await page.getByTestId('node-send').click()
		await page.getByTestId('inspector').getByTestId('step-configure').click()
		const dialog = page.getByTestId('step-configure-dialog')
		await dialog.getByRole('button', { name: 'Correspondent', exact: true }).click()
		await page.getByRole('option', { name: 'City Power' }).click()
		await dialog.getByRole('button', { name: 'Document type', exact: true }).click()
		await page.getByRole('option', { name: 'Invoice' }).click()
		await dialog.getByRole('button', { name: 'Tags', exact: true }).click()
		await page.getByRole('option', { name: 'house' }).click()
		await page.getByRole('option', { name: 'taxes' }).click()
		await page.keyboard.press('Escape')
		await dialog.getByTestId('configure-done').click()

		await expect.poll(async () => {
			const detail = await (await page.request.get(`/api/v1/workflows/${id}`)).json() as { draft: { steps: { settings: Record<string, unknown> }[] } }
			return detail.draft.steps[0]!.settings
		}).toMatchObject({ correspondent: 'City Power', documentType: 'Invoice', tags: ['house', 'taxes'] })
	}
	finally {
		await fake.close()
	}
})
