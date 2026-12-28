import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { readFileSync } from 'node:fs'

const { origin, token } = JSON.parse(readFileSync(0, 'utf8'))
const inspectUntil = process.env.KANBANSHIFT_E2E_INSPECT_UNTIL
const browser = await chromium.launch(inspectUntil
  ? { channel: 'msedge', headless: false, args: ['--window-size=1640,1040'] }
  : undefined)

try {
  // Keep a fixed viewport in both headless and headed modes so column hit targets stay deterministic.
  const context = await browser.newContext({ viewport: { width: 1600, height: 960 } })
  let imageRequests = 0
  const fixtureImage = 'https://assets.example.test/kanban-fixture.png'
  await context.route(fixtureImage, (route) => {
    imageRequests++
    return route.fulfill({
      contentType: 'image/png',
      body: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2S8AAAAASUVORK5CYII=', 'base64'),
    })
  })
  const response = await context.request.post(origin + '/api/auth/exchange', {
    headers: { Origin: origin },
    data: { token },
  })
  assert.equal(response.status(), 200)

  const page = await context.newPage()
  const errors = []
  page.on('pageerror', (e) => errors.push(e.message || e.name))
  page.setDefaultTimeout(20000)

  const button = (name) => page.getByRole('button', { name, exact: typeof name === 'string' })
  const workspace = page.getByRole('dialog').filter({ has: button('Back to board') })
  // Retries opening the workspace if a card remounts across columns mid-click or lands inside dnd-kit's 50ms post-drag click suppression.
  const openCardWorkspace = async (issueKey, { cardSelector = '[data-card]', timeout = 20000 } = {}) => {
    const deadline = Date.now() + timeout
    let lastError = null

    while (Date.now() < deadline) {
      if (await workspace.isVisible()) {
        return
      }

      const targetCard = page.locator(cardSelector).filter({ hasText: issueKey }).first()
      const remaining = Math.max(500, deadline - Date.now())

      try {
        await targetCard.waitFor({ state: 'visible', timeout: Math.min(5000, remaining) })
        await targetCard.dblclick({ timeout: Math.min(3000, remaining) })
      } catch (err) {
        lastError = err
        if (await workspace.isVisible()) {
          return
        }
        continue
      }

      try {
        await workspace.waitFor({ state: 'visible', timeout: Math.min(1500, Math.max(500, deadline - Date.now())) })
        return
      } catch (err) {
        lastError = err
      }
    }

    throw new Error(`Workspace dialog did not open for ${issueKey}: ${lastError?.message ?? 'timeout'}`)
  }

  const workspaceTab = (name) => workspace.getByRole('tablist', { name: 'Ticket workspace' }).getByRole('tab', { name })

  await page.goto(origin)

  // The dark theme is the default, and a start never stores it.
  const storedTheme = () => page.evaluate(() => localStorage.getItem('kanbanshift.theme.v2'))
  await page.locator('html.dark').waitFor()
  assert.equal(await storedTheme(), null, 'A start must not store the default theme')

  // 1. Jira view must not show the removed "Requirements from Jira" settings card.
  await button('Jira').click()
  await page.getByRole('region', { name: 'Atlassian connection' }).waitFor()
  assert.equal(await page.getByText('Requirements from Jira').count(), 0, 'Requirements from Jira card should be removed')

  // Import fake ticket PROJ-30 (no explicit AC, accessible linked issue PROJ-31).
  await button('Advanced: search with JQL').click()
  await page.getByLabel('JQL', { exact: true }).fill('key = PROJ-30')
  await button('Search').click()
  await page.getByRole('checkbox', { name: 'Select PROJ-30' }).check()
  await button('Import 1 to Backlog').click()
  await page.getByLabel('Import results').getByRole('button', { name: 'Open' }).click()
  await workspace.waitFor()

  // 2. Verify the slim header, the theme button, and the Ticket tab a Backlog ticket opens on.
  const navbar = workspace.locator('header[aria-label="Workspace navigation"]')
  const navbarBox = await navbar.boundingBox()
  assert.ok(navbarBox && navbarBox.height <= 40, `Expected a slim header of at most 40px, got height=${navbarBox?.height}`)

  assert.equal(await workspaceTab('Ticket').getAttribute('aria-selected'), 'true')
  assert.equal(await workspace.getByRole('tab', { name: 'Activity' }).count(), 0, 'Workspace must not show Activity tab')
  assert.equal(await workspaceTab('Logs').getAttribute('aria-selected'), 'false', 'Logs is available without taking focus from Ticket')

  // The status bar stays in view under the workspace: dark, system, light and dark again.
  const statusBar = page.getByRole('contentinfo')
  await statusBar.getByRole('button', { name: 'Use system theme' }).click()
  await statusBar.getByRole('button', { name: 'Switch to light theme' }).click()
  assert.equal(await page.locator('html.dark').count(), 0)
  assert.equal(await storedTheme(), 'light')
  await statusBar.getByRole('button', { name: 'Switch to dark theme' }).click()
  await page.locator('html.dark').waitFor()
  assert.equal(await storedTheme(), 'dark')

  const panel = workspace.getByRole('complementary', { name: 'Ticket panel' })
  await panel.getByRole('button', { name: 'Show more' }).click()
  await panel.getByRole('region', { name: 'Related issues' }).waitFor()
  const relatedText = await panel.getByRole('region', { name: 'Related issues' }).innerText()
  assert.ok(relatedText.includes('PROJ-31'), 'Expected linked issue PROJ-31 in Overview')
  assert.ok(relatedText.includes('Shared Auth Service'), 'Expected enriched linked issue summary')
  assert.ok(relatedText.includes('Use OIDC with PKCE'), 'Expected enriched linked issue description')
  await panel.getByRole('button', { name: 'Load comments' }).click()
  const comments = panel.getByRole('region', { name: 'Comments' })
  await comments.getByRole('button', { name: /Request JSON/ }).click()
  await comments.getByRole('button', { name: /Response JSON/ }).click()
  await comments.getByText('"ord-42"', { exact: true }).waitFor()
  await comments.getByText('"ok"', { exact: true }).waitFor()
  const imageLink = comments.getByRole('link', { name: 'View image' })
  assert.equal(await imageLink.getAttribute('href'), fixtureImage)
  assert.equal(imageRequests, 0)
  const reviewImage = process.env.KANBANSHIFT_E2E_REVIEW_IMAGE
  if (reviewImage) {
    await page.screenshot({ path: reviewImage })
  }
  const [imageTab] = await Promise.all([page.waitForEvent('popup'), imageLink.click()])
  await imageTab.waitForLoadState('load')
  assert.equal(imageTab.url(), fixtureImage)
  assert.equal(imageRequests, 1)
  await imageTab.close()

  // Return to clean Board: no Board search box, no Board Model control, no auto-opened right sidebar.
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  assert.equal(await page.getByRole('textbox', { name: 'Search board' }).count(), 0)
  assert.equal(await page.getByRole('button', { name: /^Model ·/ }).count(), 0, 'Model control moved into workspace composer')
  assert.equal(await page.getByRole('complementary', { name: 'Ticket panel' }).count(), 0, 'Board stays uncluttered without right sidebar')

  const dragCardToColumn = async (cardLocator, columnLocator, label) => {
    await cardLocator.scrollIntoViewIfNeeded()
    await columnLocator.scrollIntoViewIfNeeded()
    const cardBox = await cardLocator.boundingBox()
    const colBox = await columnLocator.boundingBox()
    assert.ok(cardBox && colBox, `Card and ${label} column must be visible`)
    const startX = cardBox.x + cardBox.width / 2
    const startY = cardBox.y + cardBox.height / 2
    const targetX = colBox.x + colBox.width / 2
    const targetY = colBox.y + Math.min(200, Math.max(90, colBox.height / 2))

    // Verify the draggable card itself receives hit-testing at the pointer start coordinate.
    const hitsCard = await page.evaluate(({ x, y }) => {
      const el = document.elementFromPoint(x, y)
      return Boolean(el && el.closest('[data-card]'))
    }, { x: startX, y: startY })
    assert.ok(hitsCard, `Pointer start (${startX}, ${startY}) did not hit the draggable card before dragging to ${label}`)

    await page.mouse.move(startX, startY)
    await page.mouse.down()
    // Cross dnd-kit PointerSensor's 6px activation threshold before gliding into the target column.
    await page.mouse.move(startX + 12, startY, { steps: 4 })
    await page.mouse.move(targetX, targetY, { steps: 14 })
    // Wait for dnd-kit's real droppable hover state (`ring-inset` on BoardColumn) instead of a fixed sleep. The board scrolls by itself while a
    // card is near its edge, so the pointer follows the column, as a hand does.
    const columnId = await columnLocator.getAttribute('data-column')
    const hovered = () =>
      page.evaluate(() => Array.from(document.querySelectorAll('[data-column]')).find((c) => c.className.includes('ring-inset'))?.dataset.column ?? null)
    const until = Date.now() + 5000
    let over = await hovered()
    while (over !== columnId) {
      assert.ok(Date.now() < until, `The dragged card is over ${over ?? 'no column'} instead of ${label}`)
      const box = await columnLocator.boundingBox()
      await page.mouse.move(box.x + box.width / 2 + (Date.now() % 7), targetY, { steps: 2 })
      await page.waitForTimeout(50)
      over = await hovered()
    }

    await page.mouse.up()
    return { cardBox, colBox, targetX, targetY }
  }

  // 3. Drag PROJ-30 from Backlog column to Explain column.
  const card = page.locator('[data-card]').filter({ hasText: 'PROJ-30' }).first()
  const explainColumn = page.locator('[data-column="explain"]').first()
  await card.waitFor()
  const dragInfo = await dragCardToColumn(card, explainColumn, 'Explain')

  // Start Ticket shows both agent roles and defaults to a live terminal.
  const setupDialog = page.getByRole('dialog', { name: /Start PROJ-30/ })
  try {
    await setupDialog.waitFor()
  } catch (err) {
    throw new Error(`Start dialog did not open after drag (${JSON.stringify(dragInfo)}): ${err.message}`)
  }
  const startForm = setupDialog.getByRole('form', { name: 'Start ticket' })
  await startForm.getByRole('button', { name: /Worktree/ }).waitFor()
  await startForm.getByRole('button', { name: /Local branch/ }).waitFor()
  await startForm.getByRole('region', { name: 'Implementation', exact: true }).waitFor()
  await startForm.getByRole('region', { name: 'Code Review', exact: true }).waitFor()
  await startForm.getByRole('combobox', { name: /Code agent provider/i }).selectOption('claudeCode')
  assert.equal(await startForm.getByRole('region', { name: 'Workspace preview' }).count(), 0, 'Workspace preview block should be removed')
  assert.equal(await startForm.getByRole('button', { name: /Git commands/ }).count(), 0, 'Git commands block should be removed')
  const liveTerminalToggle = startForm.getByRole('checkbox', { name: /Open live interactive terminal/ })
  assert.equal(await liveTerminalToggle.isChecked(), true, 'Start Ticket should open the terminal by default')
  await liveTerminalToggle.uncheck()

  await startForm.getByRole('button', { name: 'Formal Verification Required' }).click()
  const formalSettings = page.getByRole('dialog', { name: 'Formal Verification settings' })
  await formalSettings.getByRole('checkbox', { name: /Run formal verification/ }).waitFor()
  await page.keyboard.press('Escape')
  await formalSettings.waitFor({ state: 'detached' })
  await startForm.getByRole('button', { name: 'Evidence Verification Optional' }).click()
  const evidenceSettings = page.getByRole('dialog', { name: 'Evidence Verification settings' })
  await evidenceSettings.getByRole('button', { name: 'Close settings' }).click()

  // Full access is the default for the code changes. The first ticket of a project asks for it once.
  await startForm.getByRole('button', { name: 'Start Explain', exact: true }).click()
  await page.getByRole('alertdialog', { name: /Enable Full access/ }).getByRole('button', { name: 'Enable Full access' }).click()
  await setupDialog.waitFor({ state: 'detached' })
  await workspace.waitFor()

  // 4. Watch real incremental non-JSON Summary arrive BEFORE Explain finishes in ChatStream (single LiveStepStream).
  const liveExplain = workspace.getByRole('region', { name: 'Live Explain output' })
  await liveExplain.waitFor()
  await liveExplain.getByText(/Linked OIDC auth service/).waitFor()
  const liveText = await liveExplain.innerText()
  assert.ok(!liveText.includes('"summary"'), `Expected non-JSON summary during streaming, got: ${liveText}`)
  assert.ok(!liveText.includes('```json'), `Expected stripped JSON fence during streaming, got: ${liveText}`)

  // Explain stays readable on its column. The Plan tab opens with its questions and Move to Plan; the chat keeps one line.
  const explainReady = workspace.getByRole('region', { name: 'Explain ready' })
  await explainReady.waitFor()
  assert.ok((await workspace.getByTestId('chat-stream-scroll').innerText()).includes('Linked OIDC auth service'), 'Expected the Explain summary in the chat')
  const moveToPlan = workspace.getByRole('region', { name: 'Move to Plan' })
  await moveToPlan.getByLabel('Should PKCE state persist across tabs?').waitFor()
  assert.equal(await workspaceTab('Plan').getAttribute('aria-selected'), 'true')
  assert.equal(await explainReady.getByRole('textbox').count(), 0, 'Explain questions belong in the Plan tab, not in the chat')
  assert.equal(await workspace.getByRole('button', { name: 'Confirm AC' }).count(), 0, 'No-AC ticket must not pause on Confirm AC')
  assert.equal(await workspace.getByText('Needs your input').count(), 0, 'No-AC ticket must not show Needs your input')

  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })

  const explainedCard = page.locator('[data-column="explain"] [data-card]').filter({ hasText: 'PROJ-30' })
  await explainedCard.waitFor()
  assert.equal(await page.locator('[data-column="plan"] [data-card]').filter({ hasText: 'PROJ-30' }).count(), 0)
  await dragCardToColumn(explainedCard, page.locator('[data-column="plan"]'), 'Plan')

  await page.waitForFunction(async () => {
    const res = await fetch('/api/projects')
    if (!res.ok) return false
    const projects = await res.json()
    if (!projects.length) return false
    const tRes = await fetch(`/api/projects/${projects[0].id}/tickets`)
    const tickets = await tRes.json()
    const t = tickets.find((x) => x.issueKey === 'PROJ-30')
    return t && (t.column === 'plan' || t.column === 'implement')
  }, null, { timeout: 25000 })
  await explainedCard.waitFor({ state: 'detached' })
  await page.locator('[data-column]:not([data-column="explain"]) [data-card]').filter({ hasText: 'PROJ-30' }).first().waitFor({ state: 'visible' })

  // 6. A ticket in Plan opens on the Plan tab; New shell in the Terminal tab launches a lock-free shell for this ticket only.
  await openCardWorkspace('PROJ-30', { cardSelector: '[data-column]:not([data-column="explain"]) [data-card]' })
  assert.equal(await page.getByRole('dialog', { name: /Open terminal/i }).count(), 0, 'Opening workspace must not open TerminalLaunchDialog')
  assert.equal(await workspaceTab('Plan').getAttribute('aria-selected'), 'true')
  await workspace.getByRole('region', { name: 'Running step' }).getByRole('button', { name: 'Stop' }).waitFor()
  assert.equal(await workspace.getByRole('tab', { name: 'Activity' }).count(), 0, 'No Activity tab inside ticket workspace')
  assert.equal(await workspaceTab('Logs').getAttribute('aria-selected'), 'false', 'Logs is available without taking focus from Plan')
  assert.equal(await workspace.getByRole('region', { name: 'Agent terminals' }).count(), 0, 'No global AgentDock inside ticket workspace')

  await workspaceTab(/^Terminal/).click()
  const ticketTerminal = workspace.getByTestId('workspace-terminal')
  await ticketTerminal.waitFor()
  await ticketTerminal.getByRole('button', { name: 'New shell' }).click()
  const shellTab = ticketTerminal.locator('[data-terminal-tab]').first()
  await shellTab.waitFor()
  const shellTerminalId = await shellTab.getAttribute('data-terminal-tab')
  assert.ok(shellTerminalId, 'Expected workspace shell terminal id')
  assert.match(await shellTab.innerText(), /Shell/)
  const terminalBox = await ticketTerminal.boundingBox()
  assert.ok(
    terminalBox && terminalBox.width >= 350 && terminalBox.height >= 250,
    `Expected a full-size workspace terminal (>=350x250), got ${JSON.stringify(terminalBox)}`,
  )

  // Reading another tab keeps the same shell.
  await workspaceTab(/^Changes/).click()
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
  await workspaceTab(/^Terminal/).click()
  await ticketTerminal.locator(`[data-terminal-tab="${shellTerminalId}"]`).waitFor()

  // Opt-in Open in CLI launches an interactive agent CLI (kind: "agent") without TerminalLaunchDialog.
  await ticketTerminal.getByRole('button', { name: 'Open in CLI' }).click()
  assert.equal(await page.getByRole('dialog', { name: /Open terminal/i }).count(), 0, 'Open in CLI must not open TerminalLaunchDialog')
  await ticketTerminal.getByRole('tab', { name: /PROJ-30 · (Claude Code|Codex)/ }).first().waitFor()

  // 7. The chat input changes the model of the ticket's agent. While a step runs the choice is pending. It survives a reload.
  const opus = workspace.getByTestId('pending-lead-badge').filter({ hasText: /Opus/ }).or(workspace.getByRole('button', { name: /^Model .*Opus/ })).first()
  await workspace.getByRole('button', { name: /^Model / }).click()
  const modelPopover = workspace.getByRole('dialog', { name: 'Model and reasoning' })
  await modelPopover.getByRole('radiogroup', { name: 'Model' }).getByRole('radio', { name: /Opus/ }).first().click()
  await modelPopover.getByRole('button', { name: 'Apply' }).click()
  await opus.waitFor()

  // A reload lands on Chat (D3), so the Board is one click away in the main navigation.
  await page.reload()
  await page.getByRole('main', { name: 'Chat', exact: true }).waitFor()
  await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: /^Board/ }).click()
  await openCardWorkspace('PROJ-30')
  await opus.waitFor()
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })

  // 8. Forward drop guard: dragging directly to a later column before the step passes asks to confirm skipping.
  const cardForGuard = page.locator('[data-card]').filter({ hasText: 'PROJ-30' }).first()
  const testingColumn = page.locator('[data-column="testing"]').first()
  const guardDrag = await dragCardToColumn(cardForGuard, testingColumn, 'Testing')
  const skipDialog = page.getByRole('alertdialog', { name: /Move PROJ-30 to Testing/ })
  try {
    await skipDialog.waitFor({ timeout: 10000 })
    await skipDialog.getByRole('button', { name: 'Cancel' }).click()
    await skipDialog.waitFor({ state: 'detached' })
  } catch (err) {
    const alerts = await page.getByRole('alert').allInnerTexts()
    throw new Error(`Expected forward-drag skip dialog after drag (${JSON.stringify(guardDrag)}), alerts=${JSON.stringify(alerts)}: ${err.message}`)
  }

  // 9. A second Backlog ticket opens the same dialog pre-filled with saved project defaults.
  await openCardWorkspace('PROJ-1')
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  const proj1StartDialog = page.getByRole('dialog', { name: /Start PROJ-1/ })
  await proj1StartDialog.waitFor()
  await proj1StartDialog.getByRole('button', { name: /Worktree/ }).waitFor()
  await proj1StartDialog.getByRole('button', { name: /Local branch/ }).waitFor()
  await proj1StartDialog.getByRole('checkbox', { name: 'Open live interactive terminal' }).and(page.locator(':enabled')).uncheck()
  await proj1StartDialog.getByRole('button', { name: 'Start Explain', exact: true }).click()
  await proj1StartDialog.waitFor({ state: 'detached' })
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  await page.locator('[data-column="explain"] [data-card]').filter({ hasText: 'PROJ-1' }).waitFor()
  assert.equal(await page.getByRole('dialog', { name: /Start PROJ-1/ }).count(), 0)

  assert.deepEqual(errors, [], `Unexpected page errors: ${errors.join('; ')}`)
} finally {
  await browser.close()
}
