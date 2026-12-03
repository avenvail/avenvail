import { expect, type Page } from '@playwright/test'

const userName = 'admin'
const password = process.env.AVENVAIL_E2E_PASSWORD ?? 'e2e correct horse battery'
const secret = process.env.AVENVAIL_E2E_SECRET ?? ''

export async function signIn(page: Page) {
  await page.goto('/')
  const setup = page.getByRole('button', { name: 'Create administrator' })
  const login = page.getByRole('button', { name: 'Sign in' })
  const upload = page.getByRole('button', { name: 'Upload' })
  await expect(setup.or(login).or(upload)).toBeVisible()
  if (await setup.isVisible()) {
    await page.getByLabel('Bootstrap secret').fill(secret)
    await page.getByLabel('User name').fill(userName)
    await page.getByLabel('Password', { exact: true }).fill(password)
    await page.getByLabel('Confirm password').fill(password)
    await page.getByRole('button', { name: 'Create administrator' }).click()
    await page.getByRole('button', { name: 'Continue' }).click()
    await page.getByRole('button', { name: 'Continue' }).click()
    await page.getByRole('button', { name: 'Skip for now' }).click()
    await page.getByRole('link', { name: 'Go to files' }).click()
  }
  else if (await login.isVisible()) {
    await page.getByLabel('User name').fill(userName)
    await page.getByLabel('Password').fill(password)
    await login.click()
  }
  await expect(upload).toBeVisible()
}
