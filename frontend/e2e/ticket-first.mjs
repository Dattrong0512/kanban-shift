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
        await targetCard.click({ timeout: Math.min(3000, remaining) })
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

  await page.goto(origin)

  // Default theme is Claude-style pure white light (no .dark class on <html>).
  assert.equal(await page.locator('html.dark').count(), 0, 'Default theme should be light')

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

  // 2. Open the Info drawer inside the ticket workspace and verify linked issue context and comments.
  await workspace.getByRole('button', { name: 'Open ticket info' }).click()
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
    // Wait for dnd-kit's real droppable hover state (`ring-inset` on BoardColumn) instead of a fixed sleep.
    const columnId = await columnLocator.getAttribute('data-column')
    await page.waitForFunction(
      (id) => {
        const col = document.querySelector(`[data-column="${id}"]`)
        return Boolean(col && col.className.includes('ring-inset'))
      },
      columnId,
      { timeout: 5000 },
    )
    await page.mouse.up()
    return { cardBox, colBox, targetX, targetY }
  }

  // 3. Drag PROJ-30 from Backlog column to Explain column.
  const card = page.locator('[data-card]').filter({ hasText: 'PROJ-30' }).first()
  const explainColumn = page.locator('[data-column="explain"]').first()
  await card.waitFor()
  const dragInfo = await dragCardToColumn(card, explainColumn, 'Explain')

  // Setup Gate Modal opens with Open live interactive terminal UNCHECKED and no Workspace preview / Git commands blocks.
  const setupDialog = page.getByRole('dialog', { name: /Set up PROJ-30/ })
  try {
    await setupDialog.waitFor()
  } catch (err) {
    throw new Error(`Setup dialog did not open after drag (${JSON.stringify(dragInfo)}): ${err.message}`)
  }
  const startForm = setupDialog.getByRole('form', { name: 'Start ticket' })
  await startForm.getByRole('combobox', { name: 'Code agent' }).selectOption('claudeCode')
  await startForm.getByRole('button', { name: /Workspace options/ }).click()
  assert.equal(await startForm.getByRole('region', { name: 'Workspace preview' }).count(), 0, 'Workspace preview block should be removed')
  assert.equal(await startForm.getByRole('button', { name: /Git commands/ }).count(), 0, 'Git commands block should be removed')
  const liveTerminalToggle = startForm.getByRole('checkbox', { name: /Open live interactive terminal/ })
  assert.equal(await liveTerminalToggle.isChecked(), false, 'Start/Backlog drop must not auto-check interactive terminal')

  await startForm.getByRole('button', { name: 'Start', exact: true }).click()
  await setupDialog.waitFor({ state: 'detached' })
  await workspace.waitFor()

  // 4. Watch real incremental non-JSON Summary arrive BEFORE Explain finishes in ChatStream (single LiveStepStream).
  const liveExplain = workspace.getByRole('region', { name: 'Live Explain output' })
  await liveExplain.waitFor()
  await liveExplain.getByText(/Linked OIDC auth service/).waitFor()
  const liveText = await liveExplain.innerText()
  assert.ok(!liveText.includes('"summary"'), `Expected non-JSON summary during streaming, got: ${liveText}`)
  assert.ok(!liveText.includes('```json'), `Expected stripped JSON fence during streaming, got: ${liveText}`)

  // Explain stays readable on its column with an explicit Move to Plan CTA until the user moves the ticket.
  const explainReady = workspace.getByRole('region', { name: 'Explain ready' })
  await explainReady.waitFor()
  const explainText = await explainReady.innerText()
  assert.ok(explainText.includes('Linked OIDC auth service'), `Expected completed Explain summary, got: ${explainText}`)
  assert.ok(explainText.includes('Should PKCE state persist across tabs?'), `Expected completed Explain question, got: ${explainText}`)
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
    return t && (t.column === 'plan' || t.column === 'planReview' || t.column === 'implement')
  }, null, { timeout: 25000 })
  await explainedCard.waitFor({ state: 'detached' })
  await page.locator('[data-column]:not([data-column="explain"]) [data-card]').filter({ hasText: 'PROJ-30' }).first().waitFor({ state: 'visible' })

  // 6. Clicking a configured board card opens TicketWorkspaceOverlay with instant terminal (no TerminalLaunchDialog),
  // detaching via Keep running and clicking the card again reattaches the exact same terminalId.
  await openCardWorkspace('PROJ-30', { cardSelector: '[data-column]:not([data-column="explain"]) [data-card]' })
  assert.equal(await page.getByRole('dialog', { name: /Open terminal/i }).count(), 0, 'Instant terminal must not open TerminalLaunchDialog')
  const dock = workspace.getByRole('region', { name: 'Agent terminals' })
  const terminalTab = dock.locator('[data-terminal-tab]').first()
  await terminalTab.waitFor()
  const firstTerminalId = await terminalTab.getAttribute('data-terminal-tab')
  assert.ok(firstTerminalId, 'Expected terminal tab id')

  await button(/^Close PROJ-30 .*terminal/).click()
  await button('Keep running').click()
  await dock.locator(`[data-terminal-tab="${firstTerminalId}"]`).waitFor({ state: 'detached' })

  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })

  // Clicking the configured board card reattaches the exact same terminalId with one click.
  await openCardWorkspace('PROJ-30')
  await workspace.getByRole('region', { name: 'Agent terminals' }).waitFor()
  const reattachedTab = dock.locator(`[data-terminal-tab="${firstTerminalId}"]`)
  await reattachedTab.waitFor()
  assert.equal(await reattachedTab.getAttribute('data-terminal-tab'), firstTerminalId)

  await workspace.getByRole('group', { name: 'Workspace pane mode' }).getByRole('button', { name: /^Changes/ }).click()
  await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()

  // 7. Model & effort selection lives in the workspace composer ModelEffortPopover and persists across reloads.
  const modelTrigger = workspace.getByRole('button', { name: /^Model / })
  await modelTrigger.click()
  const modelPopover = workspace.getByRole('dialog', { name: 'Model and effort' })
  await modelPopover.waitFor()
  await modelPopover.getByRole('button', { name: 'More models' }).click()
  await modelPopover.getByRole('button', { name: /Opus/ }).first().click()
  await workspace.getByRole('button', { name: /^Model .*Opus/ }).waitFor()

  await page.reload()
  await openCardWorkspace('PROJ-30')
  await workspace.getByRole('button', { name: /^Model .*Opus/ }).waitFor()
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })

  // 8. Forward drop guard: dragging directly to an adjacent later column must show a short actionable error and keep ticket out of it.
  const cardForGuard = page.locator('[data-card]').filter({ hasText: 'PROJ-30' }).first()
  const planReviewColumn = page.locator('[data-column="planReview"]').first()
  const guardDrag = await dragCardToColumn(cardForGuard, planReviewColumn, 'Plan Review')
  try {
    await page.getByRole('alert').filter({ hasText: /Testing and Code Review are never skipped/i }).waitFor({ timeout: 10000 })
  } catch (err) {
    const alerts = await page.getByRole('alert').allInnerTexts()
    throw new Error(`Expected forward-drag guard alert after drag (${JSON.stringify(guardDrag)}), alerts=${JSON.stringify(alerts)}: ${err.message}`)
  }

  // 9. Second backlog ticket reuses saved project defaults without showing Setup dialog again.
  await openCardWorkspace('PROJ-1')
  await workspace.getByRole('button', { name: 'Start ticket', exact: true }).click()
  await workspace.getByRole('button', { name: 'Back to board' }).click()
  await workspace.waitFor({ state: 'detached' })
  await page.locator('[data-column="explain"] [data-card]').filter({ hasText: 'PROJ-1' }).waitFor()
  assert.equal(await page.getByRole('dialog', { name: /Set up PROJ-1/ }).count(), 0)

  assert.deepEqual(errors, [], `Unexpected page errors: ${errors.join('; ')}`)
} finally {
  await browser.close()
}
