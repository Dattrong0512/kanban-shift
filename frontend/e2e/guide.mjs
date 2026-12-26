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

  const host = page.locator('#arch-api-0')
  await host.press('Enter')
  assert.equal(await host.getAttribute('aria-pressed'), 'true')
  assert.equal(await page.locator('#arch-detail-host').isVisible(), true)
  const database = page.locator('#arch-db')
  await database.press('Enter')
  assert.equal(await database.getAttribute('aria-pressed'), 'true')
  assert.equal(await host.getAttribute('aria-pressed'), 'false')
  assert.equal(await page.locator('#arch-detail-host').count(), 0)
  assert.equal(await page.locator('#arch-detail-database').isVisible(), true)

  await page.locator('[data-route="terminal"]').press('Enter')
  assert.match(await page.locator('#route-caption').innerText(), /Chat and terminal/)

  // Every hop and box must resolve, or a tour or click would stop midway.
  const missing = await page.evaluate(() => [
    ...Object.values(archTours).flat().flatMap((hop) => [hop.edge, hop.node]).filter((name) => !archEl(name)),
    ...archNodes.map((node) => node.dataset.component).filter((id) => !detailTitles[id] || !archTemplates.querySelector(`[data-detail="${id}"]`)),
  ])
  assert.deepEqual(missing, [])
  await page.goto(`${page.url().split('#')[0]}#providers`)
  assert.equal(await page.locator('#arch-detail-providers').isVisible(), true)

  assert.deepEqual(errors, [])
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth === innerWidth), true)
  console.log('Interactive guide works by keyboard at mobile width.')
} finally {
  await browser.close()
}
