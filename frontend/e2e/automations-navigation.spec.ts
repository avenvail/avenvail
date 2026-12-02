import { expect, test, type Page } from '@playwright/test'
import { signIn } from './helpers'

function nav(page: Page) {
  return page.getByTestId('nav-main')
}

async function expectCurrent(page: Page, label: string) {
  await expect(nav(page).locator('[aria-current="page"]')).toHaveText(new RegExp(`^${label}`))
}

test('automations navigation: sidebar group, page identities, editor breadcrumb and inspector', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  await signIn(page)

  await page.goto('/')
  await expect(nav(page).getByRole('link', { name: 'Workflows' })).toBeHidden()
  await nav(page).getByRole('button', { name: 'Automations' }).click()
  await expect(page).toHaveURL(/\/automations$/)
  await expectCurrent(page, 'Workflows')
  await expect(page.getByTestId('automations-tabs')).toHaveCount(0)

  await nav(page).getByRole('link', { name: 'Connections' }).click()
  await expect(page).toHaveURL(/\/automations\/connections$/)
  await expectCurrent(page, 'Connections')
  await expect(page.getByTestId('connection-new')).toBeVisible()

  await nav(page).getByRole('link', { name: 'Quarantine' }).click()
  await expectCurrent(page, 'Quarantine')
  await expect(page.getByTestId('quarantine')).toBeVisible()

  await page.goto('/automations?tab=connections')
  await expect(page).toHaveURL(/\/automations\/connections$/)
  await page.goto('/')
  await page.goto('/automations/quarantine')
  await expect(nav(page).getByRole('link', { name: 'Workflows' })).toBeVisible()

  const name = `e2e-${run}-nav`
  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-name').fill(name)
  await page.getByTestId('workflow-create').click()
  await expect(page.getByTestId('workflow-title')).toHaveText(name)
  await expectCurrent(page, 'Workflows')
  await expect(page.getByTestId('workflow-breadcrumb').getByRole('link', { name: 'Workflows' })).toBeVisible()

  await expect(page.getByTestId('inspector')).toBeHidden()
  await page.getByTestId('node-trigger').click()
  await expect(page.getByTestId('inspector')).toBeVisible()
  await page.getByTestId('workflow-canvas').click({ position: { x: 400, y: 40 } })
  await expect(page.getByTestId('inspector')).toBeHidden()
  await page.getByTestId('inspector-toggle').click()
  await page.getByTestId('inspector-pin').click()
  await expect(page.getByTestId('inspector-empty')).toBeVisible()
  await page.getByTestId('node-trigger').click()
  await page.getByTestId('workflow-canvas').click({ position: { x: 400, y: 40 } })
  await expect(page.getByTestId('inspector-empty')).toBeVisible()
  await page.getByTestId('inspector-pin').click()

  await page.getByRole('tab', { name: 'Settings' }).click()
  await expect(page).toHaveURL(/tab=settings/)
  await expect(page.getByTestId('settings-name')).toHaveValue(name)
  await expectCurrent(page, 'Workflows')

  await page.getByRole('tab', { name: 'Runs' }).click()
  await expect(page).toHaveURL(/tab=runs/)

  await page.getByTestId('workflow-breadcrumb').getByRole('link', { name: 'Workflows' }).click()
  await expect(page).toHaveURL(/\/automations$/)
  await page.getByTestId('workflow-search').fill(name)
  await expect(page.getByTestId('workflow-row')).toHaveCount(1)
  await page.getByTestId('workflow-status-filter').click()
  await page.getByRole('option', { name: 'Active', exact: true }).click()
  await expect(page.getByTestId('workflow-no-matches')).toBeVisible()
  await page.getByTestId('workflow-status-filter').click()
  await page.getByRole('option', { name: 'Not published', exact: true }).click()
  await expect(page.getByTestId('workflow-row')).toHaveCount(1)
  await expect(page.getByTestId('workflow-row').getByTestId('workflow-status')).toHaveText('Not published')
})
