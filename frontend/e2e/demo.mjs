// The public demo (docs/demo.html): one ticket runs from Backlog to a commit, and the page asks no other server for anything.
import assert from 'node:assert/strict'
import path from 'node:path'
import { chromium } from 'playwright'
import { serveDocs } from './serveDocs.mjs'

const { origin, close } = await serveDocs()
const shots = process.env.KANBANSHIFT_DEMO_SHOTS
const video = process.env.KANBANSHIFT_DEMO_VIDEO
const viewport = { width: 1500, height: 900 }

const browser = await chromium.launch()
const page = await browser.newPage({
  viewport,
  colorScheme: video ? 'dark' : 'light',
  ...(video ? { recordVideo: { dir: path.dirname(video), size: viewport } } : {}),
})
const shot = async (name, hold = 1300) => {
  if (shots) {
    await page.screenshot({ path: path.join(shots, `${name}.png`) })
  }
  if (video) {
    await page.waitForTimeout(hold)
  }
}
try {
  page.setDefaultTimeout(30000)
  const errors = []
  page.on('pageerror', (error) => errors.push(error.message))
  page.on('request', (request) => {
    if (!request.url().startsWith(origin) && !/^(data|blob):/.test(request.url())) {
      errors.push(`request ${request.url()}`)
    }
  })
  page.on('response', (response) => {
    if (response.status() >= 400) {
      errors.push(`${response.status()} ${response.url()}`)
    }
  })

  if (video) {
    await page.addInitScript(() => {
      window.kanbanshiftDesktop = {
        platform: 'win32',
        version: '0.13.1',
        getUpdateMode: async () => 'check',
        getUpdate: async () => ({
          state: 'available',
          version: '0.13.2',
          url: 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v0.13.2',
          manual: false,
        }),
        notify: () => {},
        onUpdate: () => () => {},
        onOpenTicket: () => () => {},
      }
    })
  }

  await page.goto(origin + '/demo.html')
  await page.getByRole('main', { name: 'Chat', exact: true }).waitFor()
  await page.getByRole('complementary', { name: 'About this demo' }).getByText('Go to Board, double-click SHOP-21 in Backlog and press Start ticket.').waitFor()
  await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: /^Board/ }).click()
  await page.locator('[data-column="backlog"]').waitFor()
  await shot('board')
  await page.getByRole('button', { name: /^SHOP-21 / }).first().dblclick()
  const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  await shot('start-ticket')
  await page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start Explain', exact: true }).click()
  await page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await workspace.getByText(/how long a session lasts/).first().waitFor()
  await shot('thinking')
  await workspace.getByRole('region', { name: 'Explain ready' }).getByRole('button', { name: 'Open Plan' }).click()
  await workspace.getByRole('region', { name: 'Move to Plan' }).getByRole('button', { name: 'Move to Plan' }).click()
  await workspace.getByRole('region', { name: 'Plan ready' }).getByRole('button', { name: 'Open Plan' }).click()
  await workspace.getByRole('group', { name: 'Plan decision' }).getByRole('button', { name: 'Approve' }).click()
  await shot('implement')
  await workspace.getByRole('region', { name: 'Code Review: Passed' }).waitFor({ timeout: 60000 })
  await workspace.getByRole('heading', { name: 'Remember me on the sign-in form' }).locator('xpath=following-sibling::span').filter({ hasText: /^Done$/ }).waitFor()
  await workspace.getByRole('tab', { name: /^Changes/ }).click()
  await workspace.getByRole('region', { name: /^Diff of/ }).getByText('remember').first().waitFor()
  await shot('changes')
  await workspace.getByPlaceholder(/^Commit message/).fill('SHOP-21: Remember me on the sign-in form')
  await workspace.getByRole('button', { name: 'Commit All' }).click()
  await workspace.getByText('Changes (0)').waitFor()
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await page.locator('[data-column="done"] [data-card]').filter({ hasText: 'SHOP-21' }).waitFor()

  await page.getByRole('button', { name: /^SHOP-4 / }).first().dblclick()
  await workspace.getByRole('tab', { name: 'Files', exact: true }).click()
  for (const name of ['src', 'auth']) {
    await workspace.getByRole('tree').getByText(name, { exact: true }).click()
  }

  await workspace.getByRole('treeitem').filter({ hasText: 'session.ts' }).dblclick()
  await workspace.locator('.monaco-editor .view-line').first().waitFor()
  await shot('editor')
  await workspace.getByRole('button', { name: 'Back to board' }).click()

  await page.getByRole('button', { name: 'Usage', exact: true }).click()
  await page.getByRole('region', { name: 'Usage overview' }).waitFor()
  await shot('usage')
  if (video) {
    await page.getByRole('button', { name: 'Update available', exact: true }).click()
    await page.getByRole('dialog', { name: 'Update', exact: true }).waitFor()
    await shot('update')
    await page.keyboard.press('Escape')
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    await page.getByRole('heading', { name: 'Settings', exact: true }).waitFor()
    await page.getByRole('radio', { name: /Light/ }).click()
    await shot('settings-light', 2200)
  }
  assert.deepEqual(errors, [])
} catch (error) {
  await shot('failed')
  throw error
} finally {
  const recorded = page.video()
  await page.context().close()
  if (video && recorded) {
    await recorded.saveAs(video)
  }
  await browser.close()
  close()
}
