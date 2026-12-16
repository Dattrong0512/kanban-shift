import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { readFileSync } from 'node:fs'
import { vietnameseSamples } from './vietnameseSamples.mjs'

const { origin, token } = JSON.parse(readFileSync(0, 'utf8'))
// Optional README capture: KANBANSHIFT_SCREENSHOTS=<folder> saves PNGs at the main steps and a video of the run (dark theme).
const shots = process.env.KANBANSHIFT_SCREENSHOTS
const browser = await chromium.launch()
try {
  const options = { viewport: { width: 1600, height: 960 } }
  if (shots) {
    options.colorScheme = 'dark'
    options.recordVideo = { dir: shots, size: { width: 1600, height: 960 } }
  }

  const context = await browser.newContext(options)
  const response = await context.request.post(origin + '/api/auth/exchange', { headers: { Origin: origin }, data: { token } })
  assert.equal(response.status(), 200)
  const page = await context.newPage()
  const errors = []
  page.on('pageerror', (e) => errors.push(e.name))
  page.setDefaultTimeout(15000)
  const button = (name) => page.getByRole('button', { name, exact: typeof name === 'string' })
  const tab = (name) => page.getByRole('tab', { name })
  const shot = async (name) => {
    if (shots) {
      await page.waitForTimeout(400)
      await page.screenshot({ path: `${shots}/${name}.png` })
    }
  }
  await page.goto(origin)
  await button('Jira').click()
  await page.getByLabel('JQL', { exact: true }).fill('key = PROJ-2')
  await button('Search').click()
  await page.getByRole('checkbox', { name: 'Select PROJ-2' }).check()
  await shot('jira-import')
  await button('Import 1 to Backlog').click()
  await page.getByLabel('Import results').getByRole('button', { name: 'Open' }).click()
  await button('Board').click()
  // Ticket panel (3 tabs): the header Start button opens the Start form on Overview.
  const panel = page.getByRole('complementary', { name: 'Ticket panel' })
  await tab('Overview').click()
  await panel.getByRole('button', { name: 'Start', exact: true }).click()
  const startForm = page.getByRole('form', { name: 'Start ticket' })
  await page.getByRole('combobox', { name: 'Code agent' }).selectOption('claudeCode')
  await page.getByRole('combobox', { name: 'Remote base branch' }).selectOption('origin/main')
  await startForm.getByRole('button', { name: 'Start', exact: true }).click()
  // Git delivery appears only at Done.
  await panel.getByRole('region', { name: 'Git delivery' }).waitFor({ timeout: 90000 })
  await shot('workflow-done')
  await tab(/Changes/).click()
  await button(/login.txt/).click()
  await page.getByText(/validate email/).first().waitFor()
  await shot('changes-diff')
  await tab('Overview').click()
  const delivery = page.getByRole('region', { name: 'Git delivery' })
  assert.match(await delivery.getByRole('textbox').inputValue(), /^PROJ-2: Add email validation/)
  const committed = page.waitForResponse((r) => r.url().endsWith('/delivery/commit'))
  await delivery.getByRole('button', { name: 'Commit 1 file' }).click()
  assert.equal((await committed).status(), 200)
  assert.match((await delivery.getByRole('status').innerText()).trim(), /^Committed [a-f0-9]{7}$/)
  await page.getByRole('region', { name: 'Done' }).getByText('Committed', { exact: true }).waitFor()
  await shot('board-delivery')
  await tab('Chat').click()
  await page.getByLabel('Message to the agent').waitFor()
  await shot('chat')
  await tab('Overview').click()
  await page.getByRole('complementary', { name: 'Ticket panel' }).getByText(/PROJ-2/).first().waitFor()
  // Rare controls (Jira watcher, permissions, versions) live behind Advanced.
  await button('Advanced').click()
  await page.getByText(/Jira watcher · disabled/).click()
  await page.getByLabel('Watch mode').selectOption('notify')
  await button('Save watcher').click()
  await page.getByText(/Jira watcher · notify/).waitFor()
  await page.getByLabel('Watch mode').selectOption('disabled')
  await button('Save watcher').click()
  await page.getByText(/Jira watcher · disabled/).waitFor()
  await page.reload()
  await button(/^PROJ-2 .*Done/).waitFor()
  await button('Settings').click()
  await button('Memory').click()
  await page.getByLabel('Memory text').fill(vietnameseSamples.signInWithEmail)
  await button('Add candidate').click()
  await button('Verify').click()
  await page.getByText(/verified · manual · v2/).waitFor()
  await shot('memory')
  await page.getByLabel('Search memory').fill(vietnameseSamples.signInFolded)
  await page.getByText(vietnameseSamples.signInWithEmail, { exact: true }).waitFor()
  await button('Archive').click()
  await page.getByText(/archived · manual · v3/).waitFor()
  await button('Automation').click()
  await page.getByLabel('Name', { exact: true }).fill('login-guide')
  await page.getByLabel('Definition').fill('Test keyboard navigation on sign in.')
  await button('Save for review').click()
  await page.getByText(/login-guide · skill · Project · v1 · Disabled/).click()
  await button('Trust and enable').click()
  await page.getByText(/login-guide · skill · Project · v1 · Enabled/).waitFor()
  await shot('automation')
  assert.deepEqual(errors, [])
} finally {
  // Closing the context finishes the video file.
  for (const context of browser.contexts()) {
    await context.close()
  }

  await browser.close()
}
