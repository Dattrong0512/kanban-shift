// Saves the pictures of the README from the public demo: npm run build:demo, then node e2e/readme-pictures.mjs. Sample data only.
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'
import { serveDocs } from './serveDocs.mjs'

const { origin, close } = await serveDocs()
const browser = await chromium.launch()
try {
  const page = await browser.newPage({ viewport: { width: 1600, height: 960 }, deviceScaleFactor: 1.5 })
  page.setDefaultTimeout(20000)
  const save = async (name) => {
    await page.mouse.move(800, 955)
    await page.waitForTimeout(900)
    await page.screenshot({ path: fileURLToPath(new URL(`../../docs/media/${name}.png`, import.meta.url)), animations: 'disabled' })
  }

  await page.goto(`${origin}/demo.html`)
  await page.locator('[data-column="backlog"]').waitFor()
  // The bar of the demo is not part of the app.
  await page.getByRole('complementary', { name: 'About this demo' }).getByRole('button', { name: 'Hide' }).click()
  await save('board')
  const rail = page.getByRole('navigation', { name: 'Main' })
  for (const [name, button] of [['agents', /^Agents/], ['usage', 'Usage']]) {
    await rail.getByRole('button', { name: button }).click()
    await save(name)
  }

  await rail.getByRole('button', { name: /^Board/ }).click()
  await page.getByRole('button', { name: /^SHOP-21 / }).first().dblclick()
  const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  await page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start Explain', exact: true }).click()
  await page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await workspace.getByRole('region', { name: 'Explain ready' }).getByRole('button', { name: 'Open Plan' }).click()
  await workspace.getByRole('region', { name: 'Move to Plan' }).getByRole('button', { name: 'Move to Plan' }).click()
  await workspace.getByRole('region', { name: 'Plan ready' }).getByRole('button', { name: 'Open Plan' }).click()
  await workspace.getByRole('group', { name: 'Plan decision' }).getByRole('button', { name: 'Approve' }).click()
  await workspace.getByRole('region', { name: 'Code Review: Passed' }).waitFor({ timeout: 60000 })
  await workspace.getByRole('tab', { name: /^Changes/ }).click()
  await workspace.getByRole('region', { name: /^Diff of/ }).getByText('remember').first().waitFor()
  await save('workspace')
  console.log(await workspace.getByRole('tab').allInnerTexts())
  await workspace.getByRole('tab', { name: /^(Verification|Test)/ }).first().click()
  await save('verification')
} finally {
  await browser.close()
  close()
}
