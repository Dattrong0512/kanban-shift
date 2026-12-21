import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { vietnameseSamples } from './vietnameseSamples.mjs'

const { origin, token, projectId, projectRoot } = JSON.parse(readFileSync(0, 'utf8'))
const inspectUntil = process.env.KANBANSHIFT_E2E_INSPECT_UNTIL
const browser = await chromium.launch(inspectUntil
  ? { channel: 'msedge', headless: false, args: ['--window-size=1500,970'] }
  : undefined)
try {
  const context = await browser.newContext({ viewport: inspectUntil ? null : { width: 1600, height: 960 } })
  const response = await context.request.post(origin + '/api/auth/exchange', { headers: { Origin: origin }, data: { token } })
  assert.equal(response.status(), 200)
  const page = await context.newPage()
  const errors = []
  page.on('pageerror', (e) => errors.push(e.name))
  page.setDefaultTimeout(15000)
  const button = (name) => page.getByRole('button', { name, exact: typeof name === 'string' })
  const tab = (name) => page.getByRole('tab', { name })
  const environmentRequests = []
  page.on('request', (request) => {
    if (request.url().includes('/api/onboarding')) {
      environmentRequests.push(request.url())
    }
  })
  await page.goto(origin)
  await button('Jira').click()
  await button('Advanced: search with JQL').click()
  await page.getByLabel('JQL', { exact: true }).fill('key = PROJ-2')
  await button('Search').click()
  await page.getByRole('checkbox', { name: 'Select PROJ-2' }).check()
  await button('Import 1 to Backlog').click()
  await page.getByLabel('Import results').getByRole('button', { name: 'Open' }).click()
  await button('Back to board').click()
  // Right panel shows Overview only; Start opens the centered Setup Gate Modal.
  const panel = page.getByRole('complementary', { name: 'Ticket panel' })
  await panel.getByRole('button', { name: 'Start', exact: true }).click()
  const setupDialog = page.getByRole('dialog', { name: /Set up PROJ-2/ })
  const startForm = setupDialog.getByRole('form', { name: 'Start ticket' })
  await startForm.getByRole('combobox', { name: 'Code agent' }).selectOption('claudeCode')
  await startForm.getByRole('button', { name: /Workspace options/ }).click()
  await startForm.getByRole('combobox', { name: 'Base branch' }).click()
  await startForm.getByRole('option', { name: /origin\/main/ }).first().click()
  const liveTerminalToggle = startForm.getByRole('checkbox', { name: /Open live interactive terminal/ })
  await liveTerminalToggle.check()
  await startForm.getByRole('button', { name: 'Start', exact: true }).click()
  await setupDialog.waitFor({ state: 'detached' })
  const dock = page.getByRole('region', { name: 'Agent terminals' })
  const terminalTab = dock.locator('[data-terminal-tab]')
  const id = await terminalTab.getAttribute('data-terminal-tab')
  const terminalUrl = origin + '/api/terminals/' + id
  const waitForTerminal = async (predicate, label, timeoutMs = 45000) => {
    const deadline = Date.now() + timeoutMs
    let last = null
    while (Date.now() < deadline) {
      last = await page.evaluate(async (url) => {
        const result = await fetch(url)
        return result.ok ? await result.json() : null
      }, terminalUrl)
      if (last && predicate(last)) {
        return last
      }
      await new Promise((resolve) => setTimeout(resolve, 150))
    }
    throw new Error(`Timed out waiting for ${label} (last terminal=${JSON.stringify(last?.terminal ? { cols: last.terminal.cols, rows: last.terminal.rows } : null)})`)
  }
  const waitForOutput = async (text) => {
    await waitForTerminal((snap) => snap.scrollback.includes(text), `output containing ${JSON.stringify(text)}`)
  }
  await waitForOutput('FAKE_TERM_READY')
  const input = dock.locator('.xterm-helper-textarea')
  await input.focus()
  await page.keyboard.type('PASTE_MODE')
  await page.keyboard.press('Enter')
  await waitForOutput('\x1b[?2004h')
  await page.keyboard.type('BURST:1048576')
  await page.keyboard.press('Enter')
  await waitForOutput('BURST_DONE:')
  await button(/^Close PROJ-2 .*terminal/).click()
  await button('Keep running').click()
  await terminalTab.waitFor({ state: 'detached' })
  const inputs = []
  const resizes = []
  page.on('websocket', (socket) => {
    socket.on('framesent', ({ payload }) => {
      for (const part of payload.toString().split('\x1e').filter(Boolean)) {
        const message = JSON.parse(part)
        if (message.target === 'SendTerminalInput' && message.arguments[0] === id) {
          inputs.push(message.arguments[1])
        } else if (message.target === 'ResizeTerminal' && message.arguments[0] === id) {
          resizes.push({ via: 'signalr', cols: message.arguments[1], rows: message.arguments[2] })
        }
      }
    })
  })
  page.on('request', (request) => {
    if (request.method() === 'POST' && request.url() === `${terminalUrl}/resize`) {
      const data = request.postDataJSON()
      resizes.push({ via: 'rest', cols: data?.cols, rows: data?.rows })
    }
  })
  await page.reload()
  await button(/^Sessions/).click()
  await page.getByRole('region', { name: 'Running in background' }).getByText('Show').waitFor()
  await page.keyboard.press('Escape')
  await button(/^PROJ-2 .*Explain/).click()
  await terminalTab.waitFor()
  assert.equal(await terminalTab.getAttribute('data-terminal-tab'), id)
  await input.focus()
  await input.evaluate((element) => {
    const clipboardData = new DataTransfer()
    clipboardData.setData('text/plain', 'first\nsecond\nthird\nfourth\nfifth')
    element.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData }))
  })
  await page.keyboard.press('Enter')
  await waitForOutput('fifth')
  assert.ok(inputs.includes('\x1b[200~first\rsecond\rthird\rfourth\rfifth\x1b[201~'), 'Expected a single bracketed paste')

  const workspace = page.getByRole('dialog').filter({ has: button('Back to board') })
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
  const overlaySize = await waitForTerminal(() => true, 'workspace terminal size')
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  assert.equal(await terminalTab.getAttribute('data-terminal-tab'), id)
  await waitForTerminal(
    (snap) => snap.terminal.cols !== overlaySize.terminal.cols || snap.terminal.rows !== overlaySize.terminal.rows,
    'terminal resize after returning to the board',
  )

  const originalViewport = page.viewportSize()
  const cdp = originalViewport ? null : await context.newCDPSession(page)
  const nativeWindow = cdp ? await cdp.send('Browser.getWindowForTarget') : null
  const setWindowSize = async (size) => {
    if (originalViewport) {
      await page.setViewportSize(size)
      return
    }
    const getBounds = async () => (await cdp.send('Browser.getWindowBounds', { windowId: nativeWindow.windowId })).bounds
    const getViewport = () => page.evaluate(() => ({ width: window.innerWidth, height: window.innerHeight }))
    const beforeBounds = await getBounds()
    const beforeViewport = await getViewport()
    let lastBounds = beforeBounds
    let lastViewport = beforeViewport
    for (let attempt = 0; attempt < 3; attempt++) {
      if (lastBounds.windowState !== 'normal') {
        await cdp.send('Browser.setWindowBounds', { windowId: nativeWindow.windowId, bounds: { windowState: 'normal' } })
        const normalDeadline = Date.now() + 2000
        while (Date.now() < normalDeadline) {
          lastBounds = await getBounds()
          if (lastBounds.windowState === 'normal') {
            break
          }
          await new Promise((resolve) => setTimeout(resolve, 100))
        }
      }
      await cdp.send('Browser.setWindowBounds', { windowId: nativeWindow.windowId, bounds: { width: size.width, height: size.height } })
      let settledViewport = null
      const settleDeadline = Date.now() + 2000
      while (Date.now() < settleDeadline) {
        await new Promise((resolve) => setTimeout(resolve, 100))
        lastBounds = await getBounds()
        lastViewport = await getViewport()
        const boundsReady = lastBounds.windowState === 'normal' &&
          Math.abs(lastBounds.width - size.width) <= 16 &&
          Math.abs(lastBounds.height - size.height) <= 16
        const viewportChanged = lastViewport.width !== beforeViewport.width || lastViewport.height !== beforeViewport.height
        const alreadyAtTarget = Math.abs(beforeBounds.width - size.width) <= 16 && Math.abs(beforeBounds.height - size.height) <= 16
        if (boundsReady && (viewportChanged || alreadyAtTarget)) {
          if (settledViewport && settledViewport.width === lastViewport.width && settledViewport.height === lastViewport.height) {
            return
          }
          settledViewport = lastViewport
          continue
        }
        settledViewport = null
      }
    }
    throw new Error(
      `Failed to resize native window to ${size.width}x${size.height} (bounds=${lastBounds.width}x${lastBounds.height} ${lastBounds.windowState}, viewport=${lastViewport.width}x${lastViewport.height})`,
    )
  }
  const compactSize = originalViewport ? { width: 820, height: 480 } : { width: 1024, height: 720 }
  const restoreSize = originalViewport ?? (
    nativeWindow.bounds.windowState === 'normal'
      ? { width: nativeWindow.bounds.width, height: nativeWindow.bounds.height }
      : { width: 1500, height: 970 }
  )
  const readTerminalSize = async () => {
    const beforeSnapshot = await waitForTerminal(() => true, 'terminal snapshot')
    const beforeCount = (beforeSnapshot.scrollback.match(/SIZE:\d+x\d+/g) ?? []).length
    await input.focus()
    await page.keyboard.type('SIZE')
    await page.keyboard.press('Enter')
    const afterSnapshot = await waitForTerminal(
      (snap) => (snap.scrollback.match(/SIZE:\d+x\d+/g) ?? []).length > beforeCount,
      'SIZE response from fake terminal',
    )
    const matches = afterSnapshot.scrollback.match(/SIZE:(\d+)x(\d+)/g) ?? []
    const match = /SIZE:(\d+)x(\d+)/.exec(matches[matches.length - 1])
    return { cols: Number(match[1]), rows: Number(match[2]) }
  }

  // Validate normal input, ConPTY resize on compact window, and restoration when the window grows.
  await input.focus()
  await page.keyboard.type('PING')
  await page.keyboard.press('Enter')
  await waitForTerminal((snap) => snap.scrollback.includes('PONG'), 'PONG output')
  const readBackendSize = async () => {
    const snap = await waitForTerminal(() => true, 'backend terminal size')
    return { cols: snap.terminal.cols, rows: snap.terminal.rows }
  }
  const initialBackendSize = await readBackendSize()
  const initialTermSize = await readTerminalSize()
  const resizesBeforeCompact = resizes.length
  await setWindowSize(compactSize)
  const compactSnapshot = await waitForTerminal(
    (snap) => snap.terminal.cols < initialBackendSize.cols || snap.terminal.rows < initialBackendSize.rows,
    'compact terminal resize',
  )
  const compactBackendSize = { cols: compactSnapshot.terminal.cols, rows: compactSnapshot.terminal.rows }
  assert.ok(
    resizes.length > resizesBeforeCompact,
    `Expected ResizeTerminal when shrinking window (initial=${JSON.stringify(initialBackendSize)}, compact=${JSON.stringify(compactBackendSize)}, pty=${JSON.stringify(initialTermSize)}, resizes=${JSON.stringify(resizes)})`,
  )
  await input.focus()
  await page.keyboard.type('ECHO COMPACT_OK')
  await page.keyboard.press('Enter')
  await waitForTerminal((snap) => snap.scrollback.includes('ECHOED:COMPACT_OK'), 'ECHOED:COMPACT_OK output')
  const compactTermSize = await readTerminalSize()
  assert.ok(
    compactTermSize.cols < initialTermSize.cols || compactTermSize.rows < initialTermSize.rows,
    `Expected compact PTY size (${compactTermSize.cols}x${compactTermSize.rows}) to shrink from ${initialTermSize.cols}x${initialTermSize.rows}`,
  )
  await setWindowSize(restoreSize)
  const restoredSnapshot = await waitForTerminal(
    (snap) => snap.terminal.cols > compactBackendSize.cols || snap.terminal.rows > compactBackendSize.rows,
    'restored terminal resize',
  )
  const restoredBackendSize = { cols: restoredSnapshot.terminal.cols, rows: restoredSnapshot.terminal.rows }
  const restoredTermSize = await readTerminalSize()
  assert.ok(
    restoredTermSize.cols > compactTermSize.cols || restoredTermSize.rows > compactTermSize.rows,
    `Expected restored PTY size (${restoredTermSize.cols}x${restoredTermSize.rows}) to grow from ${compactTermSize.cols}x${compactTermSize.rows}`,
  )
  console.log(
    `Terminal resize (${originalViewport ? 'headless' : 'visible-edge'}):`,
    `${initialTermSize.cols}x${initialTermSize.rows} -> ${compactTermSize.cols}x${compactTermSize.rows} -> ${restoredTermSize.cols}x${restoredTermSize.rows}`,
    `(backend ${initialBackendSize.cols}x${initialBackendSize.rows} -> ${compactBackendSize.cols}x${compactBackendSize.rows} -> ${restoredBackendSize.cols}x${restoredBackendSize.rows}, events=${resizes.length})`,
  )

  await panel.getByRole('button', { name: 'Run Explain' }).waitFor()
  await panel.getByRole('button', { name: 'Hand back to workflow' }).click()
  await panel.getByRole('button', { name: 'Start Plan' }).click()
  // Git delivery appears only at Done.
  await panel.getByRole('region', { name: 'Git delivery' }).waitFor({ timeout: 90000 })
  await page.locator('[data-column="done"] [data-card]').filter({ hasText: 'PROJ-2' }).click()
  const changes = workspace.getByRole('region', { name: 'Workspace changes' })
  if (!(await changes.isVisible())) {
    await workspace.getByRole('button', { name: 'Changes', exact: true }).click()
  }
  await changes.getByRole('button', { name: /login.txt/ }).click()
  await changes.getByText(/validate email/).first().waitFor()
  if (process.env.KANBANSHIFT_E2E_WORKSPACE_SCREENSHOT) {
    await page.screenshot({ path: process.env.KANBANSHIFT_E2E_WORKSPACE_SCREENSHOT })
  }
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await tab(/Changes/).click()
  const readChangedFile = async () => {
    await button(/login.txt/).click()
    await page.getByText(/validate email/).first().waitFor()
  }
  if (originalViewport) {
    // An expanded terminal must leave the file list and the footer usable in Changes.
    for (const viewport of [{ width: 1440, height: 740 }, { width: 1024, height: 720 }]) {
      await page.setViewportSize(viewport)
      await readChangedFile()
      const commit = button('Commit 0 files')
      await commit.scrollIntoViewIfNeeded()
      assert.ok(await commit.evaluate((element) => {
        const bounds = element.getBoundingClientRect()
        return element.contains(document.elementFromPoint(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2))
      }), 'Changes footer should scroll into view above the terminal dock')
    }
    await page.setViewportSize(originalViewport)
  } else {
    await readChangedFile()
  }
  await tab('Board').click()
  const delivery = page.getByRole('region', { name: 'Git delivery' })
  assert.match(await delivery.getByRole('textbox').inputValue(), /^PROJ-2: Add email validation/)
  const committed = page.waitForResponse((r) => r.url().endsWith('/delivery/commit'))
  await delivery.getByRole('button', { name: 'Commit 1 file' }).click()
  assert.equal((await committed).status(), 200)
  assert.match((await delivery.getByRole('status').innerText()).trim(), /^Committed [a-f0-9]{7}$/)
  await page.getByRole('region', { name: 'Done' }).getByText('Committed', { exact: true }).waitFor()
  await dock.getByRole('tab', { name: 'Logs' }).click()
  await dock.getByRole('tabpanel', { name: 'Logs' }).getByText(/Explain|Plan|Implement/).first().waitFor()
  await panel.getByText(/PROJ-2/).first().waitFor()

  // Persist a saved dock height, verify compact window clamps dock without losing it and leaves Changes/Filter clickable.
  const resizeHandle = dock.getByRole('separator', { name: 'Resize terminal dock' })
  await resizeHandle.focus()
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('ArrowUp')
  const savedDockHeight = await dock.evaluate((element) => element.offsetHeight)
  const dockStorageKey = `kanbanshift.dock.${projectId}`
  const savedDockPref = await page.evaluate((key) => JSON.parse(localStorage.getItem(key) ?? '{}').height ?? null, dockStorageKey)
  assert.equal(savedDockPref, savedDockHeight)

  await setWindowSize(compactSize)
  await page.waitForFunction(
    (height) => document.querySelector('[aria-label="Agent terminals"]').offsetHeight < height,
    savedDockHeight,
  )
  const compactDockHeight = await dock.evaluate((element) => element.offsetHeight)
  await tab(/^Changes/).click({ timeout: 3000 })
  assert.equal(await tab(/^Changes/).getAttribute('aria-selected'), 'true')
  await button('Filter').click({ timeout: 3000 })
  await page.getByRole('menu', { name: 'Board filters' }).waitFor()
  await page.getByRole('menuitemradio', { name: 'All tickets' }).click()
  assert.equal(
    await page.evaluate((key) => JSON.parse(localStorage.getItem(key) ?? '{}').height ?? null, dockStorageKey),
    savedDockHeight,
    'Compact window clamp must not overwrite saved dock height',
  )
  await setWindowSize(restoreSize)
  await page.waitForFunction(
    (height) => document.querySelector('[aria-label="Agent terminals"]').offsetHeight === height,
    savedDockHeight,
  )
  console.log(
    `Dock height (${originalViewport ? 'headless' : 'visible-edge'}):`,
    `${savedDockHeight} -> ${compactDockHeight} -> ${await dock.evaluate((element) => element.offsetHeight)} (saved=${savedDockHeight})`,
  )

  // Rare controls (Jira watcher, permissions, versions) live behind Advanced.
  await button('Advanced').click()
  await page.getByText(/Jira watcher · disabled/).click()
  await page.getByLabel('Watch mode').selectOption('notify')
  await button('Save watcher').click()
  await page.getByText(/Jira watcher · notify/).waitFor()
  await page.getByLabel('Watch mode').selectOption('disabled')
  await button('Save watcher').click()
  await page.getByText(/Jira watcher · disabled/).waitFor()
  await dock.getByRole('tab', { name: 'Activity' }).click()
  const boardReloads = []
  for (let reload = 0; reload < 5; reload++) {
    const startedAt = performance.now()
    await page.reload({ waitUntil: 'domcontentloaded' })
    await button(/^PROJ-2 .*Done/).waitFor()
    boardReloads.push(Math.round(performance.now() - startedAt))
    if (reload === 0) {
      await terminalTab.waitFor()
      assert.equal(await dock.locator('.xterm').count(), 0)
      const terminalModules = await page.evaluate(() => performance.getEntriesByType('resource')
        .filter(({ name }) => /\/assets\/Terminal(TabPanel|View)-/.test(new URL(name).pathname)))
      assert.equal(terminalModules.length, 0, 'Activity should not load the terminal renderer')
    }
  }
  console.log('Board reloads in ms:', boardReloads.join(', '))
  if (process.env.KANBANSHIFT_MEASURE_BOARD === '1') {
    const samples = []
    for (let i = 0; i < 5; i++) {
      await page.reload({ waitUntil: 'commit' })
      await button(/^PROJ-2 .*Done/).waitFor()
      samples.push(await page.evaluate(() => Math.round(performance.now())))
    }
    console.log(`Board visible after refresh (ms): ${samples.join(', ')}`)
    const gitUrl = origin + '/api/projects/' + projectId + '/git'
    assert.ok((await context.request.get(gitUrl + '/status')).ok())
    const diffTimes = []
    for (let i = 0; i < 5; i++) {
      const start = performance.now()
      const diff = await context.request.get(gitUrl + '/diff/file?mode=current&path=README.md')
      assert.ok(diff.ok())
      assert.match((await diff.json()).patch, /Changed in the project repository/)
      diffTimes.push(Math.round(performance.now() - start))
    }
    console.log(`Warm project file diff (ms): ${diffTimes.join(', ')}`)
    if (process.env.KANBANSHIFT_BOARD_REPORT) {
      writeFileSync(process.env.KANBANSHIFT_BOARD_REPORT, JSON.stringify({ reloadMillis: samples, warmDiffMillis: diffTimes }, null, 2) + '\n')
    }
  }
  await tab(/Changes/).click()
  await button(/README\.md/).click()
  await page.getByText('Changed in the project repository.', { exact: true }).waitFor()
  // Git still reports the same M status after editing an already modified tracked file.
  appendFileSync(join(projectRoot, 'README.md'), 'Changed again without staging.\n')
  await page.getByText('Changed again without staging.', { exact: true }).waitFor()
  await tab('Board').click()
  await button(/^Memory/).click()
  await button('Add memory').first().click()
  await page.getByLabel('New memory text').fill(vietnameseSamples.signInWithEmail)
  await button('Save to review queue').click()
  const memory = page.getByText(vietnameseSamples.signInWithEmail, { exact: true })
  await memory.click()
  await page.keyboard.press('e')
  const edited = vietnameseSamples.signInWithEmail + ' (edited)'
  await page.getByLabel('Edit memory text').fill(edited)
  await button('Save as candidate').click()
  await page.getByText(edited, { exact: true }).click()
  await page.keyboard.press('v')
  const verified = page.getByRole('region', { name: 'Verified memories' })
  await verified.getByText(edited).waitFor()
  await page.getByLabel('Search memory and conversations').fill(vietnameseSamples.signInFolded)
  await verified.getByText(edited).click()
  await page.keyboard.press('a')
  await verified.getByText(edited).waitFor({ state: 'detached' })
  await page.getByRole('checkbox', { name: 'Archived' }).check()
  await page.getByRole('region', { name: 'Archived memories' }).getByText(edited).waitFor()
  await button('Settings').click()
  await button('AI agent').click()
  const agentTabs = page.getByRole('tablist', { name: 'AI agent sections' })
  await agentTabs.getByRole('tab', { name: 'Skills' }).click()
  await page.getByLabel('Name', { exact: true }).fill('login-guide')
  await page.getByLabel('Skill instructions / SKILL.md').fill('Test keyboard navigation on sign in.')
  await button('Save for review').click()
  const skillRow = page.getByRole('article', { name: /login-guide/ })
  await skillRow.getByText('Needs review', { exact: true }).waitFor()
  await skillRow.getByRole('button', { name: 'Trust and enable' }).click()
  await skillRow.getByText('Enabled', { exact: true }).waitFor()
  assert.deepEqual(environmentRequests, [])
  assert.deepEqual(errors, [])
  if (inspectUntil) {
    await button('Board').click()
    await button(/^PROJ-2 .*Done/).waitFor()
    for (let i = 0; i < 420 && !existsSync(inspectUntil) && !page.isClosed(); i++) {
      await new Promise((resolve) => setTimeout(resolve, 1000))
    }
  }
} finally {
  await browser.close()
}
