// The Verification tab with its three kinds of test, the Browser QA settings, and dragging the board. The host has one ticket with a workspace.
import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { mkdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const { origin, token, command, url, output } = JSON.parse(readFileSync(0, 'utf8'))
const browser = await chromium.launch()
try {
  const context = await browser.newContext({ viewport: { width: 1200, height: 1100 } })
  const response = await context.request.post(origin + '/api/auth/exchange', { headers: { Origin: origin }, data: { token } })
  assert.equal(response.status(), 200)
  const page = await context.newPage()
  const errors = []
  page.on('pageerror', (e) => errors.push(e.message))
  page.setDefaultTimeout(20000)
  const shot = async (target, name) => {
    if (output) {
      mkdirSync(output, { recursive: true })
      await target.screenshot({ path: join(output, `${name}.png`) })
    }
  }
  // A fresh open lands on Chat (D3), so the Board is one click away in the main navigation.
  await page.goto(origin)
  await page.getByRole('main', { name: 'Chat', exact: true }).waitFor()
  await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: /^Board/ }).click()

  // Hold empty board space and drag: the columns move. A click there must not start anything.
  // A wide window fits all seven columns, so this part uses a narrow one, where they overflow. The drag starts below the columns.
  await page.setViewportSize({ width: 1000, height: 1100 })
  const backlog = page.locator('[data-column="backlog"]')
  await backlog.waitFor()
  const left = async () => (await backlog.boundingBox()).x
  const before = await left()
  const box = await backlog.boundingBox()
  await page.mouse.move(box.x + 700, box.y + 600)
  await page.mouse.down()
  await page.mouse.move(box.x + 300, box.y + 600, { steps: 6 })
  await page.mouse.up()
  assert.ok((await left()) < before - 300, 'Dragging empty space scrolls the board')
  await page.mouse.move(box.x + 500, box.y + 600)
  assert.ok((await left()) < before - 300, 'The board stays when the mouse is up')
  await page.setViewportSize({ width: 1200, height: 1100 })

  // Settings: an application with two accounts. A password never comes back.
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('button', { name: 'AI agent', exact: true }).click()
  await page.getByRole('tablist', { name: 'AI agent sections' }).getByRole('tab', { name: 'Browser QA' }).click()
  await page.getByRole('button', { name: 'Add application' }).first().click()
  const form = page.getByRole('form', { name: 'Application' })
  await form.getByLabel('Name', { exact: true }).fill('Customer Portal')
  await form.getByRole('textbox', { name: 'Start command' }).fill(command)
  await form.getByLabel('Base URL').fill(url)
  for (const [index, name] of ['Default User', 'Premium User'].entries()) {
    await form.getByRole('button', { name: 'Add account' }).click()
    await form.getByLabel(`Name of account ${index + 1}`, { exact: true }).fill(name)
    await form.getByLabel(`Username of ${name}`, { exact: true }).fill(`${index}@example.com`)
    await form.getByLabel(`Password of ${name}`, { exact: true }).fill('not a real password')
  }
  await form.getByRole('checkbox', { name: /may run this start command/ }).check()
  await shot(page, 'qa-settings-form')
  await form.getByRole('button', { name: 'Save' }).click()
  await form.getByRole('button', { name: 'Test connection' }).click()
  await form.getByText(/The app starts and answers/).waitFor()
  assert.equal(await form.getByLabel('Password of Default User').inputValue(), '')
  await page.getByRole('button', { name: 'Close', exact: true }).click()
  await page.getByRole('button', { name: 'Edit Customer Portal' }).waitFor()
  await shot(page, 'qa-settings')

  // Ticket: check the rules, then let browser QA try the case.
  await page.getByRole('button', { name: 'Board', exact: true }).click()
  await page.getByRole('button', { name: /^PROJ-1 / }).dblclick()
  const ticket = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
  await ticket.getByRole('tab', { name: /^Verification/ }).click()
  const summary = ticket.getByRole('region', { name: 'Verification', exact: true })
  await summary.getByText('Not started').waitFor()
  await shot(page, 'verification-empty')
  const formal = ticket.getByRole('region', { name: 'Formal Verification', exact: true })
  await formal.getByRole('button', { name: /^Formal Verification/ }).click()
  await formal.getByRole('button', { name: 'Check the rules' }).click()
  await formal.getByText('1 rule can break').waitFor()
  await formal.getByText('A default user opens the export link directly.').waitFor()
  await summary.getByRole('status').getByText('Failed').waitFor()

  const qa = ticket.getByRole('region', { name: 'Browser QA', exact: true })
  await qa.getByRole('button', { name: /^Browser QA/ }).first().click()
  await qa.getByText('The agent also tries the case that formal verification found.').waitFor()
  await qa.getByRole('checkbox', { name: /^Guest/ }).setChecked(false)
  await qa.getByText('2 test combinations').waitFor()
  await qa.getByLabel('Additional instructions (optional)').fill('Check that a premium user can export, and a default user cannot.')
  await shot(page, 'test-tab-before')
  await qa.getByRole('button', { name: 'Run QA' }).click()
  await qa.getByText('1 bug found').waitFor({ timeout: 90000 })
  await qa.getByText('Customer Portal · Premium User').first().waitFor()
  await summary.scrollIntoViewIfNeeded()
  await shot(page, 'test-tab-after')
  await formal.scrollIntoViewIfNeeded()
  await shot(formal, 'formal')
  await shot(qa, 'browser-qa')
  await page.setViewportSize({ width: 360, height: 800 })
  await summary.scrollIntoViewIfNeeded()
  await shot(page, 'verification-360')
  assert.deepEqual(errors, [])
} finally {
  await browser.close()
}
