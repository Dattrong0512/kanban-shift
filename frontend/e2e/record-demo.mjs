// Records the public demo, driven by the opt-in Record_demo test. It walks through the real app and keeps every answer and live event.
// The demo page plays them again (src/demo/player.ts). Sample data only: folders of this computer are replaced by neutral ones.
import { chromium } from 'playwright'
import { readFileSync, writeFileSync } from 'node:fs'

const { origin, token, folders } = JSON.parse(readFileSync(0, 'utf8'))
const TICKET = 'SHOP-21'
const entries = []
const bodies = []
const known = new Map()
const waiting = []
const refused = []

const replacements = Object.entries(folders).flatMap(([from, to]) => {
  const variants = [[from, to], [from.replaceAll('\\', '/'), to.replaceAll('\\', '/')], [from.replaceAll('\\', '\\\\'), to.replaceAll('\\', '\\\\')]]
  return variants
}).sort((a, b) => b[0].length - a[0].length)

function keep(text) {
  let clean = text
  for (const [from, to] of replacements) {
    clean = clean.replaceAll(new RegExp(from.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'gi'), () => to)
  }

  if (!known.has(clean)) {
    known.set(clean, bodies.length)
    bodies.push(clean)
  }

  return known.get(clean)
}

const browser = await chromium.launch()
try {
  const context = await browser.newContext({ colorScheme: 'light', viewport: { width: 1600, height: 960 } })
  await context.request.post(origin + '/api/auth/exchange', { headers: { Origin: origin }, data: { token } })
  const page = await context.newPage()
  page.setDefaultTimeout(20000)

  page.on('response', (response) => {
    const url = new URL(response.url())
    if (!url.pathname.startsWith('/api/') || response.request().isNavigationRequest()) {
      return
    }

    const method = response.request().method()
    const path = url.pathname + url.search
    const entry = { at: Date.now(), kind: method === 'GET' ? 'get' : 'send', url: path, status: response.status(), body: -1 }
    if (method !== 'GET') {
      entry.method = method
    }

    if (method !== 'GET' && response.status() >= 400) {
      refused.push(response.text().then((text) => `${method} ${path}: ${response.status()} ${text}`))
    }

    // An answer with an error stays an error in the demo.
    if (method === 'GET' || response.status() < 400) {
      entries.push(entry)
      waiting.push(response.text().then((text) => {
        entry.body = text ? keep(text) : -1
      }, () => undefined))
    }
  })
  page.on('websocket', (socket) => socket.on('framereceived', ({ payload }) => {
    for (const text of String(payload).split('\u001e')) {
      const message = text ? JSON.parse(text) : null
      if (message?.type === 1) {
        entries.push({ at: Date.now(), kind: 'live', target: message.target, body: keep(JSON.stringify(message.arguments[0])) })
      }
    }
  }))

  const pause = (ms = 700) => page.waitForTimeout(ms)
  const open = async (key) => {
    await page.getByRole('button', { name: new RegExp(`^${key} `) }).first().dblclick()
    const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
    await workspace.waitFor()
    await pause()
    return workspace
  }

  const eachTab = async (area) => {
    const tabs = area.getByRole('tab')
    for (let i = 0; i < await tabs.count(); i++) {
      const tab = tabs.nth(i)
      if (await tab.isVisible() && await tab.isEnabled() && !/terminal/i.test(await tab.innerText())) {
        await tab.click()
        await pause()
      }
    }
  }

  /** Opens the log of every agent session. */
  const readLogs = async (workspace) => {
    await workspace.getByRole('tab', { name: 'Logs', exact: true }).click()
    const logs = workspace.getByRole('region', { name: 'Agent session logs' })
    const loading = logs.getByText('Loading…', { exact: true }).first()
    const closed = logs.locator('button[aria-expanded="false"]')
    await logs.waitFor()
    await loading.waitFor({ state: 'detached' })
    while (await closed.count() > 0) {
      await closed.first().click()
      await loading.waitFor({ state: 'detached' })
      await pause(300)
    }
  }

  const tool = (workspace, name) =>
    workspace.getByRole('navigation', { name: 'Workspace tools' }).getByRole('button', { name: `Show or hide ${name}`, exact: true })

  /** The side chat with the Lead of the ticket. Reading only: a message would become a step of the story. */
  const openLeadChat = async (workspace) => {
    await tool(workspace, 'Chat').click()
    const chat = workspace.getByRole('complementary', { name: /^Lead chat for / })
    await chat.getByTestId('lead-chat-step').waitFor()
    await pause()
    await chat.getByRole('button', { name: 'Close Lead chat' }).click()
    await chat.waitFor({ state: 'detached' })
  }

  const openAgentTeam = async (workspace) => {
    await tool(workspace, 'Agent team').click()
    const team = page.getByRole('dialog', { name: 'Agents', exact: true })
    await team.getByLabel('Agent totals').or(team.getByText('No agents have run in this revision yet')).first().waitFor()
    await pause()
    await team.getByRole('button', { name: 'Close agents panel' }).click()
    await team.waitFor({ state: 'detached' })
  }

  /** What the message box of the project chat offers, and the command palette. */
  const tryProjectChat = async () => {
    const chat = page.getByRole('main', { name: 'Chat', exact: true })
    await chat.getByRole('button', { name: 'Add context' }).click()
    await chat.getByRole('menuitem', { name: 'File reference' }).click()
    const files = chat.getByRole('dialog', { name: 'Insert file reference' })
    await files.getByRole('option').filter({ hasText: 'signIn.ts' }).waitFor()
    await pause()
    await page.keyboard.press('Escape')
    await files.waitFor({ state: 'detached' })

    await chat.getByTestId('project-agent-trigger').click()
    const agents = chat.getByRole('dialog', { name: 'Agent and model' })
    await agents.getByRole('radiogroup', { name: 'Model' }).waitFor()
    await pause()
    await page.keyboard.press('Escape')
    await agents.waitFor({ state: 'detached' })

    await page.getByRole('button', { name: /^Open command palette/ }).click()
    const palette = page.getByRole('dialog', { name: 'Command palette' })
    await palette.getByRole('option').first().waitFor()
    await pause()
    await page.keyboard.press('Escape')
    await palette.waitFor({ state: 'detached' })
  }

  /** Opens all folders and one file. */
  const browse = async (area) => {
    await area.getByRole('tab', { name: 'Files', exact: true }).click()
    const files = area.getByRole('region', { name: 'File explorer' })
    const closed = files.locator('[role="treeitem"][aria-expanded="false"]')
    await files.getByRole('treeitem').first().waitFor()
    while (await closed.count() > 0) {
      await closed.first().click()
      // The folder counts as open before its content is here. Only then are the folders inside it known.
      await files.locator('.animate-spin').first().waitFor({ state: 'detached' })
      await pause(400)
    }

    await files.getByRole('treeitem').filter({ hasText: /\.ts$/ }).first().dblclick()
    await area.locator('.monaco-editor').first().waitFor()
    await pause()
  }

  // A fresh open lands on Chat (D3), so the Board is one click away in the main navigation.
  const mainNav = page.getByRole('navigation', { name: 'Main' })
  const openBoard = async () => {
    await page.goto(origin)
    await page.getByRole('main', { name: 'Chat', exact: true }).waitFor()
    await mainNav.getByRole('button', { name: /^Board/ }).click()
    await page.locator('[data-column="backlog"]').waitFor()
  }

  await openBoard()
  await pause(1500)

  // Every ticket with its tabs. A single click shows the preview.
  for (const key of ['SHOP-4', 'SHOP-12', 'SHOP-15', 'SHOP-18', 'SHOP-23', TICKET]) {
    await page.getByRole('button', { name: new RegExp(`^${key} `) }).first().click()
    await pause()
    const workspace = await open(key)
    await eachTab(workspace)
    await readLogs(workspace)
    await openLeadChat(workspace)
    await openAgentTeam(workspace)
    // An open file asks for changes on disk again and again, which would stop the story of this ticket.
    if (key !== TICKET) {
      await browse(workspace)
    }

    await workspace.getByRole('button', { name: 'Back to board' }).click()
    await pause(300)
  }

  // The other pages of the project. Memory opens from the top bar of Chat.
  for (const name of ['Agents', 'Jira', 'Chat', 'Memory', 'Board']) {
    const area = name === 'Memory' ? page : mainNav
    await area.getByRole('button', { name: new RegExp(`^${name}`) }).first().click()
    await pause()
    if (name === 'Chat') {
      await tryProjectChat()
    }
  }
  await page.getByRole('tab', { name: 'Changes' }).or(page.getByRole('button', { name: 'Changes', exact: true })).first().click()
  await pause(1200)

  // Usage with every period, then the settings.
  await page.getByRole('button', { name: 'Usage', exact: true }).click()
  await page.getByRole('region', { name: 'Usage overview' }).waitFor()
  for (const period of ['Last 24 hours', 'Last 7 days', 'Last 14 days', 'Last 30 days', 'Current weekly quota']) {
    await page.getByRole('button', { name: /^Usage period/ }).click()
    await page.getByRole('option', { name: period }).click()
    await pause()
  }
  await eachTab(page.getByRole('tablist', { name: 'Usage sections' }))
  await page.getByRole('tab', { name: 'Overview' }).click()
  await page.getByRole('button', { name: /^Settings/ }).first().click()
  await pause()
  const sections = page.getByRole('navigation', { name: /settings/i }).getByRole('button')
  for (let i = 0; i < await sections.count(); i++) {
    await sections.nth(i).click()
    await pause()
  }

  await openBoard()
  await pause(1500)
  await Promise.all(waiting)
  entries.push({ at: Date.now(), kind: 'start' })

  // The story that a visitor plays: one ticket from Backlog to a commit.
  const workspace = await open(TICKET)
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  await page.getByRole('checkbox', { name: 'Open live interactive terminal' }).and(page.locator(':enabled')).uncheck()
  await page.getByRole('form', { name: 'Start ticket' }).getByRole('button', { name: 'Start Explain', exact: true }).click()
  await page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await workspace.getByRole('region', { name: 'Explain ready' }).getByRole('button', { name: 'Open Plan' }).click({ timeout: 60000 })
  // The ticket has a Lead now.
  await openLeadChat(workspace)
  await workspace.getByRole('region', { name: 'Move to Plan' }).getByRole('button', { name: 'Move to Plan' }).click()
  await workspace.getByRole('region', { name: 'Plan ready' }).getByRole('button', { name: 'Open Plan' }).click({ timeout: 60000 })
  await pause(1500)
  await workspace.getByRole('group', { name: 'Plan decision' }).getByRole('button', { name: 'Approve' }).click()
  await workspace.getByRole('region', { name: 'Code Review: Passed' }).waitFor({ timeout: 60000 })
  await workspace.getByRole('heading', { name: 'Remember me on the sign-in form' }).locator('xpath=following-sibling::span').filter({ hasText: /^Done$/ }).waitFor({ timeout: 120000 })
  await pause(2000)
  await eachTab(workspace)
  await readLogs(workspace)
  await openLeadChat(workspace)
  await openAgentTeam(workspace)
  await workspace.getByRole('tab', { name: /^Changes/ }).click()
  await workspace.getByRole('tab', { name: 'Git', exact: true }).click()
  await workspace.getByPlaceholder(/^Commit message/).fill('SHOP-21: Remember me on the sign-in form')
  await workspace.getByRole('button', { name: 'Commit All' }).click()
  await pause(2500)
  await browse(workspace)
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await page.locator('[data-column="done"] [data-card]').filter({ hasText: TICKET }).waitFor()
  await pause(1500)

  await Promise.all(waiting)
  if (refused.length > 0) {
    throw new Error((await Promise.all(refused)).join('\n'))
  }

  const text = JSON.stringify({ at: Date.now(), bodies, entries })
  for (const word of ['\\Users\\', '/Users/', process.env.USERNAME ?? '', process.env.COMPUTERNAME ?? '']) {
    const left = word ? text.replaceAll(/Users[\\/]+you/g, '').toLowerCase().indexOf(word.toLowerCase()) : -1
    if (left >= 0) {
      throw new Error(`The recording still has "${word}" of this computer: …${text.slice(Math.max(0, left - 60), left + 60)}…`)
    }
  }

  writeFileSync(new URL('../src/demo/recording.json', import.meta.url), text)
  console.log(`${entries.length} entries, ${bodies.length} bodies, ${Math.round(text.length / 1024)} KB`)
} catch (e) {
  const page = browser.contexts()[0]?.pages()[0]
  await page?.screenshot({ path: process.env.KANBANSHIFT_DEMO_FAILURE ?? 'record-demo-failed.png' })
  throw e
} finally {
  await browser.close()
}
