// The public demo page (docs/demo.html): every part it promises works, and it never asks the network for anything.
import assert from 'node:assert/strict'
import { chromium } from 'playwright'

const browser = await chromium.launch()
try {
  const page = await browser.newPage({ viewport: { width: 1500, height: 900 }, colorScheme: 'light' })
  page.setDefaultTimeout(10000)
  const errors = []
  page.on('pageerror', (error) => errors.push(error.message))
  page.on('request', (request) => {
    if (!/^(file|data):/.test(request.url())) {
      errors.push(`request ${request.url()}`)
    }
  })
  await page.goto(new URL('../../docs/demo.html', import.meta.url).href)

  // Board: a card moves by drag and by its menu, and Done has its rule.
  await page.locator('article', { hasText: 'SHOP-18' }).dragTo(page.getByRole('region', { name: 'Explain' }))
  await page.getByRole('region', { name: 'Explain' }).getByText('Running').waitFor()
  await page.getByRole('button', { name: 'Move SHOP-21' }).click()
  await page.getByRole('option', { name: 'Done' }).click()
  await page.getByText('Done needs passing tests').waitFor()

  // Ticket: Full access answers the open question, and a message goes into the running step.
  await page.getByRole('button', { name: 'Lock the account after failed sign-ins' }).click()
  await page.getByRole('button', { name: /^Permission mode/ }).click()
  await page.getByRole('option', { name: /Full access/ }).click()
  await page.getByRole('button', { name: 'Use Full access' }).click()
  await page.getByText('Allowed by Full access').waitFor()
  await page.getByRole('textbox', { name: 'Message', exact: true }).fill('Also log the IP address')
  await page.keyboard.press('Enter')
  await page.getByText('To Implement').waitFor()
  assert.equal(await page.getByRole('textbox', { name: 'Message', exact: true }).inputValue(), '')

  // Context: the bar answers the pointer, and a reached size compacts on the next message.
  await page.getByRole('button', { name: 'Context', exact: true }).click()
  await page.getByRole('img', { name: /of the context used/ }).hover({ position: { x: 40, y: 4 } })
  await page.getByText(/Cached input · /).waitFor()
  await page.getByRole('button', { name: 'Auto-compact at' }).click()
  await page.getByRole('option', { name: /^✓?100K/ }).click()
  await page.keyboard.press('Escape')
  await page.getByRole('textbox', { name: 'Message', exact: true }).fill('Next')
  await page.keyboard.press('Enter')
  await page.getByText('Context reached 100K').waitFor()

  // Changes: jump, switch the layout, undo, stage and commit.
  await page.getByRole('button', { name: 'Next change' }).click()
  await page.getByRole('button', { name: 'Side by side' }).click()
  await page.getByRole('button', { name: 'Unified' }).click()
  await page.getByRole('button', { name: 'Undo changes in src/Services/Auth/LoginResult.cs' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Undo changes' }).click()
  await page.getByText('2 files', { exact: true }).waitFor()
  await page.getByRole('button', { name: '+ Stage all' }).click()
  await page.getByRole('button', { name: 'Commit staged' }).click()
  await page.getByText('Committed 2 files').waitFor()
  await page.getByRole('tab', { name: 'Terminal' }).click()
  await page.getByRole('textbox', { name: 'Terminal input' }).fill('git status')
  await page.keyboard.press('Enter')
  await page.getByText('nothing to commit').waitFor()

  // Usage: every bar has its values.
  await page.getByRole('button', { name: 'Dark theme' }).click()
  await page.getByRole('button', { name: 'Usage', exact: true }).click()
  await page.getByRole('region', { name: 'Tokens over time' }).getByRole('button').nth(12).hover()
  await page.getByRole('button', { name: /^Usage period/ }).click()
  await page.getByRole('option', { name: /30 days/ }).click()
  assert.equal(await page.locator('#try .done').count(), 7)
  await page.getByRole('button', { name: 'Reset' }).click()
  await page.getByRole('button', { name: 'Lock the account after failed sign-ins' }).click()

  // A phone scrolls the board, not the page.
  await page.setViewportSize({ width: 390, height: 800 })
  await page.getByRole('button', { name: '← Board' }).click()
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390)

  assert.deepEqual(errors, [])
} finally {
  await browser.close()
}
