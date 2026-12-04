import { expect, test, type Page } from '@playwright/test'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

function unique() {
	return Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
}

function delay(ms: number) {
	return new Promise(resolve => setTimeout(resolve, ms))
}

interface Detail { workflow: { draftChanged: boolean, publishedRevision: number | null }, draft: { steps: { id: string, settings: Record<string, unknown> }[] } }

async function workflow(page: Page, name: string, steps: object[], publish = false) {
	const edges = steps.map((s, i) => ({ from: i ? (steps[i - 1] as { id: string }).id : 'trigger', to: (s as { id: string }).id }))
	const created = await page.request.post('/api/v1/workflows', { headers, data: { name, definition: { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps, edges } } })
	expect(created.status()).toBe(201)
	const id = (await created.json()).id as string
	if (publish) expect((await page.request.post(`/api/v1/workflows/${id}/publish`, { headers })).ok()).toBe(true)
	return id
}

async function detail(page: Page, id: string) {
	return await (await page.request.get(`/api/v1/workflows/${id}`)).json() as Detail
}

const isDraftSave = (id: string) => (url: URL) => url.pathname === `/api/v1/workflows/${id}/draft`
const nameInput = (page: Page) => page.getByTestId('setting-/name').locator('input[name="/name"]')

async function openStep(page: Page, id: string) {
	await page.goto(`/automations/${id}`)
	await page.getByTestId('node-rename').click()
	await expect(nameInput(page)).toBeVisible()
}

test('a late response to an earlier save does not overwrite a newer edit', async ({ page }) => {
	const run = unique()
	const id = await workflow(page, `e2e-${run}-late-save`, [{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: `start-${run}.txt` } }])
	await openStep(page, id)

	let saves = 0
	await page.route(isDraftSave(id), async (route) => {
		if (route.request().method() !== 'PUT' || saves++ > 0) return route.continue()
		const response = await route.fetch()
		await delay(3000)
		await route.fulfill({ response })
	})

	const first = page.waitForRequest(r => r.method() === 'PUT' && isDraftSave(id)(new URL(r.url())))
	await nameInput(page).fill('')
	await first
	await nameInput(page).fill(`second-${run}.txt`)
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await delay(3500)
	expect(saves).toBe(2)
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await expect(page.getByTestId('node-rename').getByTestId('node-not-configured')).toHaveCount(0)
	await expect(page.getByTestId('setting-/name')).not.toHaveAttribute('data-issue', 'error')
	expect((await detail(page, id)).draft.steps[0]!.settings.name).toBe(`second-${run}.txt`)
})

test('discarding while a save is on its way keeps the published version', async ({ page }) => {
	const run = unique()
	const id = await workflow(page, `e2e-${run}-discard`, [{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: `published-${run}.txt` } }], true)
	await openStep(page, id)
	await expect(page.getByTestId('draft-status')).toHaveText('Version 1')

	await page.route(isDraftSave(id), async (route) => {
		if (route.request().method() === 'PUT') await delay(2000)
		await route.continue()
	})
	const sent = page.waitForRequest(r => r.method() === 'PUT' && isDraftSave(id)(new URL(r.url())))
	await nameInput(page).fill(`edited-${run}.txt`)
	await sent
	await page.getByTestId('workflow-more').click()
	await page.getByRole('menuitem', { name: 'Discard changes' }).click()
	await page.getByTestId('discard-confirm').click()

	await expect(page.getByTestId('draft-status')).toHaveText('Version 1')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await page.getByTestId('node-rename').click()
	await expect(nameInput(page)).toHaveValue(`published-${run}.txt`)
	await delay(3000)
	const saved = await detail(page, id)
	expect(saved.workflow.draftChanged).toBe(false)
	expect(saved.draft.steps[0]!.settings.name).toBe(`published-${run}.txt`)
})

test('a delayed result from the first test never replaces the second test', async ({ page }) => {
	test.setTimeout(90_000)
	const run = unique()
	const [first, second] = [`first-${run}.txt`, `second-${run}.txt`]
	for (const name of [first, second]) {
		const uploaded = await page.request.post('/api/v1/uploads', { headers, multipart: { file: { name, mimeType: 'text/plain', buffer: Buffer.from(`${name}\n`) } } })
		expect(uploaded.status()).toBe(201)
	}
	const id = await workflow(page, `e2e-${run}-tests`, [
		{ id: 'wait', type: 'avenvail.core.wait@1', settings: { duration: 'PT3S' } },
		{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: `ran-${run}.txt` } },
	])

	let firstRun: string | null = null
	await page.route(url => url.pathname === `/api/v1/workflows/${id}/test`, async (route) => {
		const response = await route.fetch()
		firstRun ??= (await response.json()).runId
		await route.fulfill({ response })
	})
	let release!: () => void
	const released = new Promise<void>((resolve) => { release = resolve })
	let firstRunReads = 0
	await page.route(url => !!firstRun && url.pathname === `/api/v1/workflow-runs/${firstRun}`, async (route) => {
		if (firstRunReads++ > 0) await released
		await route.continue().catch(() => {})
	})

	await page.goto(`/automations/${id}`)
	for (const file of [first, second]) {
		await page.getByTestId('workflow-test').click()
		await page.getByTestId('test-file').click()
		await page.getByRole('combobox').last().fill(file)
		await page.getByRole('option', { name: file }).click()
		await page.getByTestId('test-start').click()
		await expect(page.getByTestId('test-status')).toContainText(file)
		if (file === first) await expect.poll(() => firstRunReads, { timeout: 10_000 }).toBeGreaterThan(1)
	}

	await page.evaluate((name) => {
		const seen = window as unknown as { sawFirst: boolean }
		seen.sawFirst = false
		new MutationObserver(() => {
			if (document.querySelector('[data-testid="test-status"]')?.textContent?.includes(name)) seen.sawFirst = true
		}).observe(document.body, { subtree: true, childList: true, characterData: true })
	}, first)
	release()
	await expect(page.getByTestId('test-status')).toContainText('Succeeded', { timeout: 20_000 })
	await delay(1000)
	await expect(page.getByTestId('test-status')).toContainText(second)
	expect(await page.evaluate(() => (window as unknown as { sawFirst: boolean }).sawFirst)).toBe(false)
})
