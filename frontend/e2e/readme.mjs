// README capture, driven by the opt-in Readme_screenshots test: the backend already holds tickets in several workflow states.
// Saves light and dark PNG screenshots plus a light-theme video of one ticket running from Backlog to Done. Fake Jira and agents only.
import { chromium } from 'playwright'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'

// Bootstrap tokens are single-use (D12): one per browser context.
const { origin, tokens, output } = JSON.parse(readFileSync(0, 'utf8'))
const browser = await chromium.launch()

async function open(options) {
  const context = await browser.newContext({ colorScheme: 'light', ...options })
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
  await page.waitForTimeout(500)
  await page.screenshot({ path: join(output, `${name}.png`) })
}

async function setDark(page) {
  await page.getByRole('button', { name: 'Switch to dark theme' }).click()
  await page.locator('html.dark').waitFor()
}

async function select(page, key) {
  await page.getByRole('button', { name: new RegExp(`^${key} `) }).click()
  const opener = page.getByRole('button', { name: 'Open right panel' })
  if (await opener.isVisible()) {
    await opener.click()
  }
}

try {
  // The whole board: all eight columns in Warm Paper light and Warm Charcoal dark, no ticket panel.
  const wide = await open({ viewport: { width: 2560, height: 760 } })
  const closer = wide.page.getByRole('button', { name: 'Close right panel' })
  if (await closer.isVisible()) {
    await closer.click()
  }

  await wide.page.getByRole('region', { name: 'Done' }).getByText('Committed', { exact: true }).waitFor()
  await wide.page.getByRole('button', { name: /^PROJ-2 .*running/i }).waitFor()
  await wide.page.getByRole('button', { name: /^PROJ-3 .*waiting/i }).waitFor()
  await shot(wide.page, 'board-light')
  await setDark(wide.page)
  await shot(wide.page, 'board-dark')
  await wide.context.close()

  // Delivered ticket overview and chat approval-level menu in both light and dark themes.
  const { context, page } = await open({ viewport: { width: 1600, height: 960 } })
  await select(page, 'PROJ-1')
  const panel = page.getByRole('complementary', { name: 'Ticket panel' })
  await page.getByRole('tab', { name: 'Overview' }).click()
  await panel.getByRole('region', { name: 'Git delivery' }).waitFor()
  await shot(page, 'ticket-light')

  await page.getByRole('tab', { name: 'Chat' }).click()
  // Any step session of the ticket will do: the test host's clock stands still, so which one is "latest" is arbitrary.
  await page.getByPlaceholder(/Ask about this ticket/).waitFor()
  await page.getByRole('radio', { name: 'Change code' }).click()
  await page.getByRole('button', { name: 'Approval level' }).click()
  await page.getByRole('menu', { name: 'Approval level options' }).waitFor()
  await shot(page, 'approval-menu-light')
  await page.keyboard.press('Escape')

  await setDark(page)
  await page.getByRole('button', { name: 'Approval level' }).click()
  await page.getByRole('menu', { name: 'Approval level options' }).waitFor()
  await shot(page, 'approval-menu-dark')
  await page.keyboard.press('Escape')

  await page.getByRole('tab', { name: 'Overview' }).click()
  await panel.getByRole('region', { name: 'Git delivery' }).waitFor()
  await shot(page, 'ticket-dark')
  await context.close()

  // A short recording in light theme: PROJ-4 starts with Codex and moves through the columns to Done.
  const video = await open({ viewport: { width: 1600, height: 900 }, recordVideo: { dir: output, size: { width: 1600, height: 900 } } })
  await select(video.page, 'PROJ-4')
  const videoPanel = video.page.getByRole('complementary', { name: 'Ticket panel' })
  await video.page.getByRole('tab', { name: 'Overview' }).click()
  await videoPanel.getByRole('button', { name: 'Start', exact: true }).click()
  await video.page.getByRole('combobox', { name: 'Code agent' }).selectOption('codex')
  await video.page.waitForTimeout(700)
  await video.page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start', exact: true }).click()
  await videoPanel.getByRole('button', { name: 'Start Plan' }).click()
  await videoPanel.getByRole('region', { name: 'Git delivery' }).waitFor({ timeout: 120000 })
  await video.page.waitForTimeout(1600)
  await video.context.close()
} finally {
  await browser.close()
}
