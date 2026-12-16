// README capture, driven by the opt-in Readme_screenshots test: the backend already holds tickets in several workflow states.
// Saves PNG screenshots and a video of one ticket started from the browser and run to Done. Fake Jira and agents only.
import { chromium } from 'playwright'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'

// Bootstrap tokens are single-use (D12): one per browser context.
const { origin, tokens, output } = JSON.parse(readFileSync(0, 'utf8'))
const browser = await chromium.launch()

async function open(options) {
  const context = await browser.newContext({ colorScheme: 'dark', ...options })
  await context.request.post(origin + '/api/auth/exchange', { headers: { Origin: origin }, data: { token: tokens.shift() } })
  const page = await context.newPage()
  page.setDefaultTimeout(20000)
  await page.goto(origin)
  try {
    await page.getByRole('region', { name: 'Backlog' }).waitFor()
  } catch (e) {
    await page.screenshot({ path: join(output, 'failed-open.png') })
    throw e
  }

  await page.getByRole('button', { name: /Collapse sidebar/ }).click()
  return { context, page }
}

async function shot(page, name) {
  await page.waitForTimeout(600)
  await page.screenshot({ path: join(output, `${name}.png`) })
}

async function select(page, key) {
  await page.getByRole('button', { name: new RegExp(`^${key} `) }).click()
  const opener = page.getByRole('button', { name: 'Open right panel' })
  if (await opener.isVisible()) {
    await opener.click()
  }
}

try {
  // The whole board: every column, no ticket panel.
  const wide = await open({ viewport: { width: 2440, height: 640 } })
  const closer = wide.page.getByRole('button', { name: 'Close right panel' })
  if (await closer.isVisible()) {
    await closer.click()
  }

  await wide.page.getByRole('region', { name: 'Done' }).getByText('Committed', { exact: true }).waitFor()
  await wide.page.getByText(/Waiting for the provider's subscription/).waitFor()
  await shot(wide.page, 'board')
  await wide.context.close()

  // The ticket panel of the delivered ticket: workflow results, the workspace diff and the review chat.
  const { context, page } = await open({ viewport: { width: 1600, height: 960 } })
  await select(page, 'PROJ-1')
  await page.getByRole('tab', { name: 'Overview' }).click()
  await page.getByRole('complementary', { name: 'Ticket panel' }).getByRole('region', { name: 'Git delivery' }).waitFor()
  await shot(page, 'workflow')
  await page.getByRole('tab', { name: 'Chat' }).click()
  // Any step session of the ticket will do: the test host's clock stands still, so which one is "latest" is arbitrary.
  await page.getByPlaceholder(/Ask about this ticket/).waitFor()
  await shot(page, 'chat')
  await page.getByRole('tab', { name: /Changes/ }).click()
  await page.getByText('Branch vs base', { exact: true }).click()
  await page.getByRole('button', { name: /login\.ts/ }).click()
  await page.getByText(/Wrong email or password/).first().waitFor()
  await shot(page, 'changes')
  await context.close()

  // A short recording: PROJ-4 starts with Codex and moves through the columns to Done.
  const video = await open({ viewport: { width: 1600, height: 900 }, recordVideo: { dir: output, size: { width: 1600, height: 900 } } })
  await select(video.page, 'PROJ-4')
  const videoPanel = video.page.getByRole('complementary', { name: 'Ticket panel' })
  await video.page.getByRole('tab', { name: 'Overview' }).click()
  await videoPanel.getByRole('button', { name: 'Start', exact: true }).click()
  await video.page.getByRole('combobox', { name: 'Code agent' }).selectOption('codex')
  await video.page.waitForTimeout(800)
  await video.page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start', exact: true }).click()
  await videoPanel.getByRole('region', { name: 'Git delivery' }).waitFor({ timeout: 120000 })
  await video.page.waitForTimeout(2000)
  await video.context.close()
} finally {
  await browser.close()
}
