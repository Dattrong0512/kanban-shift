// README capture, driven by the opt-in Capture_board_and_workflow_media test: the backend already holds tickets in several workflow states.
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

async function openWorkspace(page, key) {
  await page.getByRole('button', { name: new RegExp(`^${key} `) }).dblclick()
  const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
  await workspace.waitFor()
  return workspace
}

try {
  // The whole board: all seven columns in Claude-style pure white light (default) and Warm Charcoal dark.
  const wide = await open({ viewport: { width: 2560, height: 760 } })
  await wide.page.getByRole('region', { name: 'Done' }).getByText('Committed', { exact: true }).waitFor()
  await wide.page.getByRole('button', { name: /^PROJ-2 .*running/i }).waitFor()
  await wide.page.getByRole('button', { name: /^PROJ-3 .*waiting/i }).waitFor()
  await shot(wide.page, 'board-light')
  await setDark(wide.page)
  await shot(wide.page, 'board-dark')
  await wide.context.close()

  // Focused 4-zone Ticket Workspace (defaulting to Code Changes) and chat Permission mode popover in both light and dark themes.
  const { context, page } = await open({ viewport: { width: 1600, height: 960 } })
  let workspace = await openWorkspace(page, 'PROJ-1')
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
  await shot(page, 'ticket-light')
  await workspace.getByRole('tab', { name: 'Plan', exact: true }).click()
  await workspace.getByRole('article', { name: 'Implementation plan' }).waitFor()
  await shot(page, 'plan-light')
  await workspace.getByRole('tab', { name: /^Changes/ }).click()

  await workspace.getByRole('button', { name: /^Permission mode:/ }).click()
  await workspace.getByRole('dialog', { name: 'Permission mode' }).waitFor()
  await shot(page, 'approval-menu-light')
  await page.keyboard.press('Escape')

  await workspace.locator('header[aria-label="Workspace navigation"]').getByRole('button', { name: 'Switch to dark theme' }).click()
  await page.locator('html.dark').waitFor()
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
  await shot(page, 'ticket-dark')
  await workspace.getByRole('button', { name: /^Permission mode:/ }).click()
  await workspace.getByRole('dialog', { name: 'Permission mode' }).waitFor()
  await shot(page, 'approval-menu-dark')
  await page.keyboard.press('Escape')
  await context.close()

  // A short recording in light theme: PROJ-4 starts with Codex and moves through the columns to Done.
  const video = await open({ viewport: { width: 1600, height: 900 }, recordVideo: { dir: output, size: { width: 1600, height: 900 } } })
  const videoWorkspace = await openWorkspace(video.page, 'PROJ-4')
  await videoWorkspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  await video.page.getByRole('button', { name: /Agent & options/ }).click()
  await video.page.getByRole('combobox', { name: 'Code agent provider' }).selectOption('codex')
  await video.page.waitForTimeout(700)
  await video.page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start Explain', exact: true }).click()
  await video.page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await videoWorkspace.getByRole('region', { name: 'Explain ready' }).getByRole('button', { name: 'Open Plan' }).click({ timeout: 30000 })
  await videoWorkspace.getByRole('region', { name: 'Move to Plan' }).getByRole('button', { name: 'Move to Plan' }).click()
  await videoWorkspace.getByRole('region', { name: 'Plan ready' }).getByRole('button', { name: 'Open Plan' }).click({ timeout: 60000 })
  await video.page.waitForTimeout(1500)
  await videoWorkspace.getByRole('group', { name: 'Plan decision' }).getByRole('button', { name: 'Approve' }).click()
  await video.page.waitForTimeout(1200)
  await videoWorkspace.getByRole('button', { name: 'Back to board' }).click()
  await video.page.locator('[data-column="done"] [data-card]').filter({ hasText: 'PROJ-4' }).waitFor({ timeout: 120000 })
  await video.page.waitForTimeout(1600)
  await video.context.close()
} finally {
  await browser.close()
}
