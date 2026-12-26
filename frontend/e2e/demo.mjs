// The public demo (docs/demo.html): one ticket runs from Backlog to a commit, and the page asks no other server for anything.
import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import http from 'node:http'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'

const root = fileURLToPath(new URL('../../docs/', import.meta.url))
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.wasm': 'application/wasm', '.woff2': 'font/woff2' }
const server = http.createServer(async (request, response) => {
  try {
    const file = path.join(root, decodeURIComponent(new URL(request.url, 'http://localhost').pathname))
    const body = await readFile(file)
    response.writeHead(200, { 'Content-Type': types[path.extname(file)] ?? 'application/octet-stream' }).end(body)
  } catch {
    response.writeHead(404).end()
  }
})
await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))
const origin = `http://127.0.0.1:${server.address().port}`
const shots = process.env.KANBANSHIFT_DEMO_SHOTS

const browser = await chromium.launch()
const page = await browser.newPage({ viewport: { width: 1500, height: 900 }, colorScheme: 'light' })
const shot = (name) => shots ? page.screenshot({ path: path.join(shots, `${name}.png`) }) : undefined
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

  await page.goto(origin + '/demo.html')
  await page.getByRole('region', { name: 'Backlog' }).waitFor()
  await shot('board')
  await page.getByRole('button', { name: /^SHOP-21 / }).first().dblclick()
  const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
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

  await page.getByRole('button', { name: 'Usage', exact: true }).click()
  await page.getByRole('region', { name: 'Usage overview' }).waitFor()
  await shot('usage')
  assert.deepEqual(errors, [])
} catch (error) {
  await shot('failed')
  throw error
} finally {
  await browser.close()
  server.close()
}
