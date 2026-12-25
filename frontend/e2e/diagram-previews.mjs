// Saves the pictures of both diagrams of docs/guide.html for the README: node e2e/diagram-previews.mjs
import { chromium } from 'playwright'

const browser = await chromium.launch()
try {
  const page = await browser.newPage({ viewport: { width: 1900, height: 1200 }, deviceScaleFactor: 2, colorScheme: 'light', reducedMotion: 'reduce' })
  await page.goto(new URL('../../docs/guide.html', import.meta.url).href)
  await page.evaluate(() => document.fonts.ready)
  for (const [id, name] of [['wf-svg', 'workflow'], ['arch-svg', 'architecture']]) {
    const diagram = page.locator(`#${id}`)
    await diagram.scrollIntoViewIfNeeded()
    await page.waitForTimeout(300)
    await diagram.screenshot({ path: new URL(`../../docs/media/${name}-preview.png`, import.meta.url).pathname.replace(/^\/(?=[A-Z]:)/i, '') })
  }
} finally {
  await browser.close()
}
