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
  const workspace = page.getByRole('dialog').filter({ has: button('Back to board') })
  const workspaceTab = (name) => workspace.getByRole('tablist', { name: 'Ticket workspace' }).getByRole('tab', { name })
  // Every fresh open and reload lands on Chat (D3), so the Board is one click away in the main navigation.
  const openBoardFromChat = async () => {
    await page.getByRole('main', { name: 'Chat', exact: true }).waitFor()
    await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: /^Board/ }).click()
  }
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
  await workspace.waitFor()
  // Start opens the Worktree / Local branch dialog.
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  const setupDialog = page.getByRole('dialog', { name: /Start PROJ-2/ })
  const startForm = setupDialog.getByRole('form', { name: 'Start ticket' })
  await startForm.getByRole('combobox', { name: 'Base branch' }).click()
  await startForm.getByRole('option', { name: /origin\/main/ }).first().click()
  await startForm.getByRole('combobox', { name: 'Code agent provider' }).selectOption('claudeCode')
  const liveTerminalToggle = startForm.getByRole('checkbox', { name: /Open live interactive terminal/ })
  assert.equal(await liveTerminalToggle.isChecked(), true, 'The live terminal is on by default')
  await startForm.getByRole('button', { name: 'Start Explain', exact: true }).click()
  await page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await setupDialog.waitFor({ state: 'detached' })
  await workspace.waitFor()
  const ticketTerminal = workspace.getByTestId('workspace-terminal')
  await ticketTerminal.waitFor()
  const terminalTab = ticketTerminal.locator('[data-terminal-tab]').first()
  await terminalTab.waitFor()
  const id = await terminalTab.getAttribute('data-terminal-tab')
  assert.ok(id, 'Expected ticket agent terminal id')
  const terminalUrl = origin + '/api/terminals/' + id
  const terminalTailUrl = terminalUrl + '?tailBytes=16384'
  const waitForTerminal = async (predicate, label, timeoutMs = 45000) => {
    const deadline = Date.now() + timeoutMs
    let last = null
    while (Date.now() < deadline) {
      const result = await context.request.get(terminalTailUrl)
      last = result.ok() ? await result.json() : null
      if (last && predicate(last)) {
        return last
      }
      await new Promise((resolve) => setTimeout(resolve, 200))
    }
    throw new Error(`Timed out waiting for ${label} (last terminal=${JSON.stringify(last?.terminal ? { cols: last.terminal.cols, rows: last.terminal.rows, status: last.terminal.status, scrollbackLen: last.scrollback?.length ?? 0, tail: last.scrollback?.slice(-240) ?? '' } : null)})`)
  }
  const waitForOutput = async (text, timeoutMs = 45000) => {
    await waitForTerminal((snap) => snap.scrollback.includes(text), `output containing ${JSON.stringify(text)}`, timeoutMs)
  }
  await waitForOutput('FAKE_TERM_READY')
  const input = ticketTerminal.locator('.xterm-helper-textarea')
  await input.focus()
  await page.keyboard.type('PASTE_MODE')
  await page.keyboard.press('Enter')
  await waitForOutput('\x1b[?2004h')
  await input.focus()
  await page.keyboard.type('BURST:1048576')
  await page.keyboard.press('Enter')
  await waitForOutput('BURST_DONE:', 90000)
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
  await openBoardFromChat()
  // Board shows the slim running-terminals pill once the surviving terminal finishes syncing after reload.
  await page.getByTestId('running-terminals-pill').waitFor()
  // Open PROJ-1 (Backlog) and check that its terminal list contains only its own terminals.
  const backlogCard = page.locator('[data-card]').filter({ hasText: 'PROJ-1' }).first()
  await backlogCard.click()
  await page.getByRole('complementary', { name: 'Ticket panel' }).getByText('PROJ-1', { exact: true }).first().waitFor()
  assert.equal(await workspace.count(), 0)
  await backlogCard.dblclick()
  await workspace.waitFor()
  await workspace.getByRole('complementary', { name: 'Ticket panel' }).waitFor()
  assert.equal(await workspaceTab('Ticket').getAttribute('aria-selected'), 'true', 'A Backlog ticket opens on its requirements')
  await workspaceTab(/^Terminal/).click()
  await ticketTerminal.waitFor()
  assert.equal(await workspace.getByRole('tab', { name: 'Activity' }).count(), 0)
  assert.equal(await workspaceTab('Logs').count(), 1)
  assert.equal(await ticketTerminal.getByRole('tab', { name: 'Logs' }).count(), 0)
  assert.equal(await workspace.locator(`[data-terminal-tab="${id}"]`).count(), 0, 'PROJ-1 workspace must not leak PROJ-2 terminals')
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })

  // The Terminal tab of PROJ-2 restores the exact running PTY with bracketed paste preserved.
  await button(/^PROJ-2 .*Explain/).dblclick()
  await workspace.waitFor()
  await Promise.all([
    page.waitForResponse(
      (r) => r.url().startsWith(terminalUrl) && r.request().method() === 'GET' && r.status() === 200,
    ),
    workspaceTab(/^Terminal/).click(),
  ])
  await ticketTerminal.waitFor()
  await ticketTerminal.locator(`[data-terminal-tab="${id}"]`).waitFor()
  await page.waitForTimeout(200)
  await input.focus()
  await input.evaluate((element) => {
    const clipboardData = new DataTransfer()
    clipboardData.setData('text/plain', 'first\nsecond\nthird\nfourth\nfifth')
    element.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData }))
  })
  await page.keyboard.press('Enter')
  await waitForOutput('fifth')
  assert.ok(inputs.includes('\x1b[200~first\rsecond\rthird\rfourth\rfifth\x1b[201~'), 'Expected a single bracketed paste')

  // Reading another tab and dragging a pane border keep the PTY; it follows the new width.
  await workspaceTab(/^Changes/).click()
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
  await workspaceTab(/^Terminal/).click()
  await ticketTerminal.locator(`[data-terminal-tab="${id}"]`).waitFor()
  const beforeDrag = await waitForTerminal(() => true, 'ticket terminal size')
  const separator = workspace.getByRole('separator', { name: 'Resize files and Git' })
  const separatorBox = await separator.boundingBox()
  await page.mouse.move(separatorBox.x + separatorBox.width / 2, separatorBox.y + 200)
  await page.mouse.down()
  await page.mouse.move(separatorBox.x - 120, separatorBox.y + 200, { steps: 8 })
  await page.mouse.up()
  await waitForTerminal((snap) => snap.terminal.cols < beforeDrag.terminal.cols, 'terminal resize after dragging the sidebar')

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
  // Keep compactSize >= 1024px wide so the desktop split terminal stays visible during ConPTY resize assertions.
  const compactSize = originalViewport ? { width: 1080, height: 520 } : { width: 1080, height: 720 }
  const restoreSize = originalViewport ?? (
    nativeWindow.bounds.windowState === 'normal'
      ? { width: nativeWindow.bounds.width, height: nativeWindow.bounds.height }
      : { width: 1500, height: 970 }
  )
  const askTerminalSize = async () => {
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
  // macOS tells the program about a new size with a signal, so its first answer can still be the old size.
  const readTerminalSize = async () => {
    const deadline = Date.now() + 45000
    for (;;) {
      const size = await askTerminalSize()
      const { terminal } = await waitForTerminal(() => true, 'terminal snapshot')
      if (size.cols === terminal.cols && size.rows === terminal.rows) {
        return size
      }
      assert.ok(Date.now() < deadline, `The program still sees ${size.cols}x${size.rows}, not ${terminal.cols}x${terminal.rows}`)
    }
  }
  // A scroll bar can take one column without any change of the window.
  const shrank = (size, from) => size.cols < from.cols - 2 || size.rows < from.rows - 2

  // Validate normal input, ConPTY resize on compact window, and restoration when the window grows.
  await input.focus()
  await page.keyboard.type('PING')
  await page.keyboard.press('Enter')
  await waitForTerminal((snap) => snap.scrollback.includes('PONG'), 'PONG output')
  const initialTermSize = await readTerminalSize()
  const initialSnapshot = await waitForTerminal(
    (snap) => snap.terminal.cols === initialTermSize.cols && snap.terminal.rows === initialTermSize.rows,
    'initial backend terminal size matching PTY',
  )
  const initialBackendSize = { cols: initialSnapshot.terminal.cols, rows: initialSnapshot.terminal.rows }
  const resizesBeforeCompact = resizes.length
  await setWindowSize(compactSize)
  const compactSnapshot = await waitForTerminal(
    (snap) => shrank(snap.terminal, initialBackendSize),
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
    shrank(compactTermSize, initialTermSize),
    `Expected compact PTY size (${compactTermSize.cols}x${compactTermSize.rows}) to shrink from ${initialTermSize.cols}x${initialTermSize.rows}`,
  )
  await setWindowSize(restoreSize)
  const restoredSnapshot = await waitForTerminal(
    (snap) => shrank(compactBackendSize, snap.terminal),
    'restored terminal resize',
  )
  const restoredBackendSize = { cols: restoredSnapshot.terminal.cols, rows: restoredSnapshot.terminal.rows }
  const restoredTermSize = await readTerminalSize()
  assert.ok(
    shrank(compactTermSize, restoredTermSize),
    `Expected restored PTY size (${restoredTermSize.cols}x${restoredTermSize.rows}) to grow from ${compactTermSize.cols}x${compactTermSize.rows}`,
  )
  console.log(
    `Terminal resize (${originalViewport ? 'headless' : 'visible-edge'}):`,
    `${initialTermSize.cols}x${initialTermSize.rows} -> ${compactTermSize.cols}x${compactTermSize.rows} -> ${restoredTermSize.cols}x${restoredTermSize.rows}`,
    `(backend ${initialBackendSize.cols}x${initialBackendSize.rows} -> ${compactBackendSize.cols}x${compactBackendSize.rows} -> ${restoredBackendSize.cols}x${restoredBackendSize.rows}, events=${resizes.length})`,
  )

  // Hand back the terminal lease (starts Explain), wait for Explain ready (D16 manual gate), then click Move to Plan.
  await workspaceTab('Ticket').click()
  const panel = workspace.getByRole('complementary', { name: 'Ticket panel' })
  await panel.getByRole('button', { name: 'Hand back to workflow' }).click()
  const explainReady = workspace.getByRole('region', { name: 'Explain ready' })
  await explainReady.waitFor({ timeout: 30000 })
  await explainReady.getByRole('button', { name: 'Open Plan' }).click()
  await workspace.getByRole('region', { name: 'Move to Plan' }).getByRole('button', { name: 'Move to Plan' }).click()

  // The workflow stops after Plan: no code changes before the user approves the plan.
  await workspace.getByRole('region', { name: 'Plan ready' }).getByRole('button', { name: 'Open Plan' }).click({ timeout: 60000 })
  await workspace.getByRole('article', { name: 'Implementation plan' }).waitFor()
  const waiting = await (await context.request.get(`${origin}/api/projects/${projectId}/workflows`)).json()
  assert.deepEqual(waiting.filter((w) => w.reason === 'approveImplementation').map((w) => [w.column, w.substate]), [['plan', 'awaitingUser']])
  await workspace.getByRole('group', { name: 'Plan decision' }).getByRole('button', { name: 'Approve' }).click()

  // Wait for ticket workflow to reach Done.
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  await page.locator('[data-column="done"] [data-card]').filter({ hasText: 'PROJ-2' }).waitFor({ timeout: 90000 })
  await page.locator('[data-column="done"] [data-card]').filter({ hasText: 'PROJ-2' }).dblclick()
  await workspace.waitFor()

  // A finished ticket opens on Changes, paired with the file tree and Git card.
  const doneSidebar = workspace.getByTestId('workspace-right-sidebar')
  const changes = workspace.getByRole('region', { name: 'Workspace changes' })
  await changes.waitFor()
  const fileTree = doneSidebar.getByRole('group', { name: 'Changed files' })
  await fileTree.getByRole('button', { name: 'login.txt, new', exact: true }).click()
  await changes.getByText(/validate email/).first().waitFor()
  if (process.env.KANBANSHIFT_E2E_WORKSPACE_SCREENSHOT) {
    await page.screenshot({ path: process.env.KANBANSHIFT_E2E_WORKSPACE_SCREENSHOT })
  }

  // The checkout picker shows only the folder name, and Undo asks before it does anything.
  const gitCard = doneSidebar.getByRole('region', { name: 'Git changes' })
  await gitCard.getByRole('button', { name: /^Checkout: / }).click()
  await gitCard.getByRole('listbox', { name: 'Checkout' }).getByRole('option', { selected: true }).getByText(/PROJ-2 · /).waitFor()
  await page.keyboard.press('Escape')
  await gitCard.getByRole('listbox', { name: 'Checkout' }).waitFor({ state: 'detached' })
  await gitCard.getByRole('button', { name: 'Undo changes in login.txt' }).click()
  const undo = page.getByRole('alertdialog', { name: 'Undo the changes in this file?' })
  await undo.getByText(/^1 new file will move to the (Recycle Bin|Trash)\.$/).waitFor()
  await undo.getByRole('button', { name: 'Cancel' }).press('Enter')

  // Stage login.txt from its diff, fill commit message, and commit via Git changes without pushing.
  await changes.getByRole('button', { name: 'Stage login.txt' }).click()
  await changes.getByRole('button', { name: 'Unstage login.txt' }).waitFor()
  await gitCard.getByRole('button', { name: 'Switch branch' }).click()
  const filter = gitCard.getByRole('textbox', { name: 'Filter branches' })
  await filter.fill('no-such-branch')
  await gitCard.getByText('No branches found.').waitFor()
  await gitCard.getByRole('button', { name: 'Remotes', exact: true }).click()
  await gitCard.getByRole('button', { name: 'Locals', exact: true }).click()
  await gitCard.getByRole('button', { name: 'New Branch' }).click()
  await gitCard.getByRole('textbox', { name: 'Branch name' }).press('Escape')
  await gitCard.getByRole('checkbox', { name: 'Amend' }).waitFor()
  await gitCard.getByText(/^Stashes \(0\)$/).waitFor()
  await gitCard.getByRole('textbox', { name: 'Commit message' }).fill('PROJ-2: Add email validation')
  const committed = page.waitForResponse((r) => r.request().method() === 'POST' && /\/git\/checkouts\/[^/]+\/commit$/.test(r.url()))
  await gitCard.getByRole('button', { name: 'Commit staged', exact: true }).click()
  assert.equal((await committed).status(), 200)
  await gitCard.getByRole('status').filter({ hasText: /^Committed [a-f0-9]{7}/ }).waitFor()

  // Edit a file in the diff of the main checkout and save it from the keyboard. The ticket keeps its evidence, because its own files stay as they are.
  await gitCard.getByRole('button', { name: /^Checkout: / }).click()
  await gitCard.getByRole('listbox', { name: 'Checkout' }).getByRole('option').filter({ hasNotText: 'PROJ-' }).first().click()
  await changes.getByRole('button', { name: 'Edit README.md' }).waitFor()
  await changes.getByText('Changed in the project repository.', { exact: true }).dblclick()
  await changes.getByRole('button', { name: 'Save README.md' }).waitFor()
  // The editor takes the focus some frames after the Save button shows, and keys pressed before that are lost. The locator reaches into its shadow root.
  await changes.locator('[role="textbox"][contenteditable="true"]:focus').waitFor()
  // The column is narrow, so End would stop where the line wraps.
  await page.keyboard.press(process.platform === 'darwin' ? 'Meta+ArrowDown' : 'Control+End')
  await page.keyboard.press('Enter')
  await page.keyboard.type('Edited in the diff.')
  await changes.getByText('Unsaved', { exact: true }).waitFor()
  const fileSaved = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/save-file'))
  await page.keyboard.press('ControlOrMeta+s')
  assert.equal((await fileSaved).status(), 200)
  await changes.getByRole('button', { name: 'Edit README.md' }).waitFor()
  await changes
    .getByText('Edited in the diff.', { exact: true })
    .waitFor()
    .catch(async (error) => {
      // What the diff shows instead, and what is on disk. The lines are in a shadow root, so innerText of the region does not have them.
      const shown = await changes.locator('[data-line]').allInnerTexts()
      throw new Error(`The saved line is not on screen. Shown: ${JSON.stringify(shown)}. File: ${JSON.stringify(readFileSync(join(projectRoot, 'README.md'), 'utf8'))}`, { cause: error })
    })
  assert.match(readFileSync(join(projectRoot, 'README.md'), 'utf8'), /Changed in the project repository\.\r?\nEdited in the diff\./)

  // Open the ticket's recorded workflow results before checking its Jira watcher settings.
  assert.equal(await workspace.getByRole('tab', { name: 'Activity' }).count(), 0)
  await workspaceTab('Logs').click()
  await workspace.getByRole('region', { name: 'Step log' }).getByText('Explain finished', { exact: true }).waitFor()

  await workspaceTab('Ticket').click()
  const donePanel = workspace.getByRole('complementary', { name: 'Ticket panel' })
  await donePanel.getByRole('button', { name: 'Advanced' }).click()
  await donePanel.getByText(/Jira watcher · disabled/).click()
  await donePanel.getByLabel('Watch mode').selectOption('notify')
  await donePanel.getByRole('button', { name: 'Save watcher' }).click()
  await donePanel.getByText(/Jira watcher · notify/).waitFor()
  await donePanel.getByLabel('Watch mode').selectOption('disabled')
  await donePanel.getByRole('button', { name: 'Save watcher' }).click()
  await donePanel.getByText(/Jira watcher · disabled/).waitFor()

  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  await page.locator('[data-column="done"]').getByText('Committed', { exact: true }).waitFor()

  // Verify Board Changes & Filter remain usable at compact viewports.
  await setWindowSize({ width: 1024, height: 720 })
  await tab(/^Changes/).click({ timeout: 3000 })
  assert.equal(await tab(/^Changes/).getAttribute('aria-selected'), 'true')
  // The filter bar belongs to the Board tab only.
  await tab('Board').click({ timeout: 3000 })
  assert.equal(await tab('Board').getAttribute('aria-selected'), 'true')
  await button('Filter').click({ timeout: 3000 })
  await page.getByRole('menu', { name: 'Board filters' }).waitFor()
  await page.getByRole('menuitemradio', { name: 'All tickets' }).click()
  await setWindowSize(restoreSize)

  const boardReloads = []
  for (let reload = 0; reload < 5; reload++) {
    const startedAt = performance.now()
    await page.reload({ waitUntil: 'domcontentloaded' })
    await openBoardFromChat()
    await button(/^PROJ-2 .*Done/).waitFor()
    boardReloads.push(Math.round(performance.now() - startedAt))
    if (reload === 0) {
      assert.equal(await page.locator('.xterm').count(), 0)
      const terminalModules = await page.evaluate(() => performance.getEntriesByType('resource')
        .filter(({ name }) => /\/assets\/Terminal(TabPanel|View)-/.test(new URL(name).pathname)))
      assert.equal(terminalModules.length, 0, 'Clean Board view should not load the terminal renderer')
    }
  }
  console.log('Board reloads in ms:', boardReloads.join(', '))
  if (process.env.KANBANSHIFT_MEASURE_BOARD === '1') {
    const samples = []
    for (let i = 0; i < 5; i++) {
      await page.reload({ waitUntil: 'commit' })
      await openBoardFromChat()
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
  await button(/^README\.md, /).click()
  await page.getByText('Changed in the project repository.', { exact: true }).waitFor()
  // Git still reports the same M status after editing an already modified tracked file.
  appendFileSync(join(projectRoot, 'README.md'), 'Changed again without staging.\n')
  await page.getByText('Changed again without staging.', { exact: true }).waitFor()
  await tab('Board').click()
  // Memory opens from the top bar of Chat; it is not one of the main destinations (D3).
  await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: 'Chat', exact: true }).click()
  await button(/^Memory/).click()
  await button('Add memory').first().click()
  await page.getByLabel('New memory text').fill(vietnameseSamples.signInWithEmail)
  await button('Save memory').click()
  const memories = page.getByRole('region', { name: 'Project memories' })
  await memories.getByText(vietnameseSamples.signInWithEmail, { exact: true }).waitFor()
  await page.getByLabel('Search memory and conversations').fill(vietnameseSamples.signInFolded)
  const memoryCard = memories.locator('article').filter({ hasText: vietnameseSamples.signInWithEmail })
  await memoryCard.waitFor()
  await memoryCard.getByRole('button', { name: 'Delete' }).click()
  await memoryCard.waitFor({ state: 'detached' })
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
