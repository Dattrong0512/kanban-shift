import { afterEach, expect, it, vi } from 'vitest'
import { TerminalPool } from './terminalPool'
import { TERMINAL_QUEUE_HIGH_WATER_BYTES } from './terminalSession'

afterEach(() => {
  vi.unstubAllGlobals()
  document.body.replaceChildren()
})

it.each(['reload', 'eviction', 'backpressure'])('restores bracketed paste after %s using the real xterm parser', async (path) => {
  vi.stubGlobal('matchMedia', () => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {} }))
  const pool = new TerminalPool()
  const onInput = vi.fn()
  const onResize = vi.fn()
  const options = { terminalId: 'term', realtime: null, onInput, onResize }
  const fetchSnapshot = vi.fn(async () => Response.json({
    terminal: { terminalId: 'term' },
    startOffset: 1024 * 1024,
    endOffset: 1024 * 1024 + 4,
    truncated: true,
    modePrefix: '\x1b[?1049h\x1b[?2004h',
    scrollback: 'tail',
  }))
  vi.stubGlobal('fetch', fetchSnapshot)
  const container = document.createElement('div')
  document.body.appendChild(container)

  try {
    if (path === 'eviction') {
      const original = pool.acquire(options)
      for (const terminalId of ['two', 'three', 'four']) {
        pool.acquire({ ...options, terminalId })
      }
      expect(original.isDisposed()).toBe(true)
    }

    const session = pool.acquire(options)
    session.attach(container)
    session.setActive(true)
    await vi.waitFor(() => expect(onResize).toHaveBeenCalledTimes(2))
    expect(onResize.mock.calls).toEqual([['term', 79, 24], ['term', 80, 24]])
    if (path === 'backpressure') {
      const startOffset = session.getLastOffset()
      const data = 'x'.repeat(TERMINAL_QUEUE_HIGH_WATER_BYTES + 1)
      session.receiveOutputChunk({ terminalId: 'term', startOffset, endOffset: startOffset + data.length, data })
      await vi.waitFor(() => expect(onResize).toHaveBeenCalledTimes(4))
      expect(fetchSnapshot).toHaveBeenCalledTimes(2)
    }

    const paste = new Event('paste', { bubbles: true, cancelable: true })
    Object.defineProperty(paste, 'clipboardData', { value: { getData: () => 'first\nsecond' } })
    container.querySelector('textarea')!.dispatchEvent(paste)
    await vi.waitFor(() => expect(onInput.mock.calls).toEqual([['term', '\x1b[200~first\rsecond\x1b[201~']]))
  } finally {
    pool.disposeAll()
  }
})
