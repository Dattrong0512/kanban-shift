// Opens the real window, so it runs only with KANBANSHIFT_E2E=1. ELECTRON_OVERRIDE_DIST_PATH uses another copy of Electron.
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { after, before, test } from 'node:test'
import { _electron, type ElectronApplication, type Page } from 'playwright-core'

const skip = process.env.KANBANSHIFT_E2E !== '1'
const ROOT = join(import.meta.dirname, '..')

const PAGE = `<!doctype html><title>Fake</title><h1>Board</h1>
<a id="own" href="/other">own</a>
<a id="foreign" href="https://example.com/issue">foreign</a>
<a id="blank" href="https://example.com/blank" target="_blank">blank</a>
<a id="file" href="file:///C:/Windows/win.ini">file</a>`

let folder: string
let answerFile: string
let server: Server
let port = 0
let app: ElectronApplication
let page: Page

function electronPath(): string {
  const folder = process.env.ELECTRON_OVERRIDE_DIST_PATH
  if (folder) {
    return join(folder, process.platform === 'win32' ? 'electron.exe' : 'Electron.app/Contents/MacOS/Electron')
  }

  return createRequire(import.meta.url)('electron') as string
}

function environment(): Record<string, string> {
  return {
    ...(process.env as Record<string, string>),
    KANBANSHIFT_DESKTOP_DATA: join(folder, 'data'),
    KANBANSHIFT_DESKTOP_BACKEND: JSON.stringify([process.execPath, join(import.meta.dirname, 'programs', 'backend.mjs'), answerFile])
  }
}

async function listen(): Promise<void> {
  server = createServer((request, response) => {
    if (request.url === '/leave') {
      response.writeHead(302, { location: 'https://example.com/redirected' }).end()
      return
    }

    response.writeHead(200, { 'content-type': 'text/html' }).end(PAGE)
  }).listen(port, '127.0.0.1')
  await once(server, 'listening')
  port = (server.address() as AddressInfo).port
}

function answer(value: object): void {
  writeFileSync(answerFile, JSON.stringify(value))
}

const works = () => answer({ ok: true, url: `http://127.0.0.1:${port}/signin?code=1`, version: '1.0.0', pid: 1 })

// A real mouse click. The locators of Playwright would wait for the navigation, which the window stops here.
async function click(selector: string): Promise<void> {
  const { x, y } = await page.evaluate((target) => {
    const box = document.querySelector(target)!.getBoundingClientRect()
    return { x: box.x + box.width / 2, y: box.y + box.height / 2 }
  }, selector)
  await page.mouse.click(x, y)
}

// For states of the app that Playwright cannot wait for.
async function until(what: string, check: () => Promise<boolean>): Promise<void> {
  const deadline = Date.now() + 15_000
  while (!(await check())) {
    assert.ok(Date.now() < deadline, `Timed out: ${what}`)
    await page.waitForTimeout(20)
  }
}

// The links and notes that would have left the app.
const outside = () => app.evaluate(() => (globalThis as any).outside as string[])

before(async () => {
  if (skip) {
    return
  }

  folder = mkdtempSync(join(tmpdir(), 'ks-desktop-'))
  answerFile = join(folder, 'answer.json')
  await listen()
  works()
  app = await _electron.launch({ executablePath: electronPath(), args: [ROOT], env: environment() })
  // Nothing may reach the browser or the notification centre of the person who runs this.
  await app.evaluate(({ shell, Notification }) => {
    const seen: string[] = ((globalThis as any).outside = [])
    shell.openExternal = async (url) => void seen.push(url)
    Notification.prototype.show = function () {
      seen.push(`note ${this.title}`)
      ;(globalThis as any).lastNote = this
    }
  })
  page = await app.firstWindow()
  await page.waitForURL('**/signin?code=1')
})

after(async () => {
  if (skip) {
    return
  }

  await app.close()
  server.closeAllConnections()
  server.close()
  rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 })
})

test('the window shows the page of the backend and gives it only the agreed interface', { skip }, async () => {
  assert.equal(await page.locator('h1').textContent(), 'Board')
  const calls = readFileSync(`${answerFile}.calls`, 'utf8').trim().split('\n').map((line) => JSON.parse(line) as string[])
  assert.deepEqual(calls, [['--desktop', '--desktop-exe', electronPath()]])
  const seen = await page.evaluate(async () => {
    const api = (window as any).kanbanshiftDesktop
    return { keys: Object.keys(api).sort(), platform: api.platform, version: api.version, update: await api.getUpdate(), node: typeof (window as any).require + typeof (window as any).process }
  })
  assert.deepEqual(seen.keys, ['cancelUpdate', 'checkForUpdate', 'getUpdate', 'getUpdateMode', 'installUpdate', 'notify', 'onOpenTicket', 'onUpdate', 'platform', 'setUpdateMode', 'version'])
  assert.equal(seen.platform, process.platform)
  assert.equal(seen.version, JSON.parse(readFileSync(join(ROOT, 'package.json'), 'utf8')).version)
  assert.deepEqual(seen.update, { state: 'unsupported' })
  assert.equal(seen.node, 'undefinedundefined')
  const modes = await page.evaluate(async () => {
    const api = (window as any).kanbanshiftDesktop
    return [await api.getUpdateMode(), await api.setUpdateMode('install'), await api.setUpdateMode('always'), await api.setUpdateMode('check')]
  })
  assert.deepEqual(modes, ['check', 'install', 'install', 'check'])
})

test('the window stays on the backend, and foreign links go to the browser', { skip }, async () => {
  const expected = ['https://example.com/issue', 'https://example.com/blank', 'https://example.com/script', 'https://example.com/redirected']
  const steps = [
    () => click('#foreign'),
    () => click('#blank'),
    () => page.evaluate(() => void window.open('https://example.com/script')),
    () => page.evaluate(() => void (location.href = '/leave'))
  ]
  // One after the other: a new navigation replaces one that has not started yet.
  for (const [index, step] of steps.entries()) {
    await step()
    await until(expected[index], async () => (await outside()).length > index)
  }

  await click('#file')
  await page.evaluate(() => void window.open('about:blank'))
  assert.equal(app.windows().length, 1)
  assert.ok(page.url().startsWith(`http://127.0.0.1:${port}/`))
  await click('#own')
  await page.waitForURL('**/other')
  assert.deepEqual(await outside(), expected)
})

test('a file of the backend opens in a window without the interface of the page', { skip }, async () => {
  const opened = app.waitForEvent('window')
  await page.evaluate(() => void window.open('/api/files/1'))
  const file = await opened
  await file.waitForSelector('h1')
  assert.equal(file.url(), `http://127.0.0.1:${port}/api/files/1`)
  assert.equal(await file.evaluate(() => typeof (window as any).kanbanshiftDesktop), 'undefined')
  // The app itself does not open here.
  await file.evaluate(() => void (location.href = '/other'))
  await file.waitForTimeout(300)
  assert.equal(file.url(), `http://127.0.0.1:${port}/api/files/1`)
  await file.close()
  assert.equal(app.windows().length, 1)
})

test('the title bar follows the theme of the page', { skip }, async () => {
  const theme = () => app.evaluate(({ nativeTheme }) => nativeTheme.themeSource)
  const paint = (color: string | null) =>
    page.evaluate((value) => {
      document.querySelector('meta[name="theme-color"]')?.remove()
      if (value) {
        document.head.append(Object.assign(document.createElement('meta'), { name: 'theme-color', content: value }))
      }
    }, color)
  await paint('#171717')
  await until('the dark title bar', async () => (await theme()) === 'dark')
  await paint('#ffffff')
  await until('the light title bar', async () => (await theme()) === 'light')
  await paint(null)
  await until('the title bar of the system', async () => (await theme()) === 'system')
})

test('the page may copy and paste, but gets no other permission', { skip }, async () => {
  const states = await page.evaluate(async () => {
    const names = ['clipboard-read', 'geolocation', 'notifications', 'camera'] as PermissionName[]
    return Promise.all(names.map((name) => navigator.permissions.query({ name }).then((permission) => permission.state)))
  })
  assert.deepEqual(states, ['granted', 'denied', 'denied', 'denied'])
})

test('a note of the page is shown, and nonsense is not', { skip }, async () => {
  await page.evaluate(() => {
    const api = (window as any).kanbanshiftDesktop
    api.notify({ title: 5 })
    api.onOpenTicket((ticketId: string) => void ((window as any).opened = ticketId))
    api.notify({ title: 'Ready to review', body: 'SHOP-21', ticketId: 'T21' })
  })
  // An answer that was asked for later proves that both notes were handled.
  await page.evaluate(() => (window as any).kanbanshiftDesktop.getUpdate())
  assert.deepEqual((await outside()).filter((line) => line.startsWith('note')), ['note Ready to review'])
  await app.evaluate(() => (globalThis as any).lastNote.emit('click'))
  await until('the ticket of the note', () => page.evaluate(() => (window as any).opened === 'T21'))
})

test('a second start shows the window that is there', { skip }, async () => {
  const window = await app.browserWindow(page)
  await window.evaluate((each) => each.minimize())
  // macOS shows the movement first.
  await until('the window to be small', () => window.evaluate((each) => each.isMinimized()))
  const second = spawn(electronPath(), [ROOT], { env: environment(), stdio: 'ignore' })
  const [code] = await once(second, 'exit')
  assert.equal(code, 0)
  await until('the window to come back', () => window.evaluate((each) => !each.isMinimized()))
  assert.equal(app.windows().length, 1)
})

test('when the backend is gone the window says so, and "Try again" brings it back', { skip }, async () => {
  server.closeAllConnections()
  server.close()
  await page.waitForSelector('text=KanbanShift stopped.')
  await assert.rejects(page.evaluate(() => (window as any).kanbanshiftDesktop.getUpdate()), /Not allowed/)

  answer({ ok: false, message: 'The port is in use.', hint: 'Close the other program <now>.' })
  await click('a.main')
  await page.waitForSelector('text=The port is in use.')
  await page.waitForSelector('text=Close the other program <now>.')

  await listen()
  works()
  await click('a.main')
  await page.waitForURL('**/signin?code=1')
  assert.equal(await page.locator('h1').textContent(), 'Board')
})

test('closing the window ends the app on Windows', { skip: skip || process.platform !== 'win32' }, async () => {
  const process = app.process()
  const ended = once(process, 'exit')
  await (await app.browserWindow(page)).evaluate((each) => each.close())
  await ended
  assert.equal(process.exitCode, 0)
  assert.ok(JSON.parse(readFileSync(join(folder, 'data', 'window.json'), 'utf8')).bounds.width > 0)
})
