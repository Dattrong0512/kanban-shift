import assert from 'node:assert/strict'
import { chromium } from 'playwright'

const browser = await chromium.launch()
try {
  const page = await browser.newPage({ viewport: { width: 390, height: 844 } })
  const errors = []
  page.on('pageerror', (error) => errors.push(error.message))
  await page.goto(new URL('../../docs/guide.html', import.meta.url).href)

  const testing = page.getByRole('button', { name: 'Testing', exact: true })
  await testing.press('Enter')
  assert.equal(await testing.getAttribute('aria-pressed'), 'true')
  assert.equal(await page.locator('#testing').isVisible(), true)
  assert.equal(await page.locator('#backlog').isVisible(), false)

  await page.getByRole('button', { name: 'Checks failed' }).press('Enter')
  assert.equal(await page.locator('#implement').isVisible(), true)
  assert.equal(await page.locator('#implement h3').evaluate((heading) => document.activeElement === heading), true)
  await page.getByRole('button', { name: 'Run verification' }).press('Enter')
  await page.getByRole('button', { name: 'Checks passed' }).press('Enter')
  await page.getByRole('button', { name: 'Approve reviewed changes' }).press('Enter')
  assert.equal(await page.locator('#done').isVisible(), true)

  const host = page.locator('#host')
  await host.press('Enter')
  assert.equal(await host.getAttribute('aria-expanded'), 'true')
  assert.equal(await page.locator('#arch-detail-host').isVisible(), true)
  await page.locator('#database').press('Enter')
  assert.equal(await page.locator('#database').getAttribute('aria-expanded'), 'true')
  assert.equal(await host.getAttribute('aria-expanded'), 'false')
  assert.equal(await page.locator('#arch-detail-host').count(), 0)
  assert.equal(await page.locator('#arch-detail-database').isVisible(), true)

  const terminal = page.locator('[data-flow="terminal"]')
  await terminal.getByRole('button', { name: 'Play', exact: true }).press('Enter')
  await terminal.getByRole('status').filter({ hasText: 'Complete' }).waitFor()
  assert.equal(await terminal.locator('[aria-current="step"]').count(), 0)

  assert.deepEqual(errors, [])
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth === innerWidth), true)
  console.log('Interactive guide works by keyboard at mobile width.')
} finally {
  await browser.close()
}
