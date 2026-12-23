import { createElement } from 'react'
import { act, render, screen, waitFor } from '@testing-library/react'
import { HubConnectionState, type HubConnection } from '@microsoft/signalr'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { Realtime } from '../../lib/realtime'
import type { TerminalDescriptor, TerminalOutputChunk } from './terminalApi'
import { TerminalElapsedClock } from './TerminalElapsedClock'
import { MAX_LIVE_TERMINALS, TerminalPool } from './terminalPool'
import {
  sliceUtf8Overlap,
  splitInputIntoChunks,
  TERMINAL_INPUT_CHUNK_BYTES,
  TERMINAL_QUEUE_HIGH_WATER_BYTES,
  TERMINAL_RESIZE_DEBOUNCE_MS,
  TERMINAL_TAIL_BYTES,
  TerminalSession,
} from './terminalSession'

interface MockTerminal {
  options: Record<string, unknown>
  unicode: { activeVersion: string }
  cols: number
  rows: number
  writes: string[]
  resets: number
  disposed: boolean
  openCount: number
  emitData: (data: string) => void
}

const mockTerminals: MockTerminal[] = []
let fitCalls = 0
let nextFitSize = { cols: 100, rows: 30 }
let webglMode: 'ok' | 'throw-once' | 'throw-always' | 'context-loss-once' | 'context-loss-always' = 'ok'
let webglAttempts = 0
let softwareWebgl = false
const contextLossHandlers: Array<() => void> = []

vi.mock('@xterm/xterm', () => {
  class FakeTerminal {
    options: Record<string, unknown>
    unicode = { activeVersion: '6' }
    cols = 80
    rows = 24
    writes: string[] = []
    resets = 0
    disposed = false
    openCount = 0
    buffer = { active: { viewportY: 0, baseY: 0 } }
    private dataListeners: Array<(data: string) => void> = []

    constructor(opts: Record<string, unknown> = {}) {
      this.options = { ...opts }
      mockTerminals.push(this)
    }

    loadAddon(addon: { activate?: (term: unknown) => void }) {
      addon.activate?.(this)
    }

    open(container: HTMLElement) {
      this.openCount += 1
      const el = document.createElement('div')
      el.className = 'xterm'
      container.appendChild(el)
    }

    write(data: string) {
      this.writes.push(data)
    }

    reset() {
      this.resets += 1
    }

    clear() {}
    scrollToBottom() {}
    focus() {}
    hasSelection() {
      return false
    }
    getSelection() {
      return ''
    }
    clearSelection() {}
    attachCustomKeyEventHandler() {}

    onData(listener: (data: string) => void) {
      this.dataListeners.push(listener)
      return {
        dispose: () => {
          this.dataListeners = this.dataListeners.filter((l) => l !== listener)
        },
      }
    }

    onScroll() {
      return { dispose: () => undefined }
    }

    emitData(data: string) {
      for (const listener of this.dataListeners) {
        listener(data)
      }
    }

    dispose() {
      this.disposed = true
    }
  }

  return { Terminal: FakeTerminal }
})

vi.mock('@xterm/addon-fit', () => {
  class FakeFitAddon {
    fit() {
      fitCalls += 1
      const latest = mockTerminals[mockTerminals.length - 1]

      if (latest) {
        latest.cols = nextFitSize.cols
        latest.rows = nextFitSize.rows
      }
    }
    dispose() {}
  }

  return { FitAddon: FakeFitAddon }
})

vi.mock('./webglSupport', () => ({ usesSoftwareWebgl: () => softwareWebgl }))

vi.mock('@xterm/addon-webgl', () => {
  class FakeWebglAddon {
    onContextLoss(cb: () => void) {
      contextLossHandlers.push(cb)
      return {
        dispose: () => {
          const idx = contextLossHandlers.indexOf(cb)

          if (idx >= 0) {
            contextLossHandlers.splice(idx, 1)
          }
        },
      }
    }

    activate() {
      webglAttempts += 1

      if (webglMode === 'throw-always') {
        throw new Error('WebGL2 context unavailable')
      }

      if (webglMode === 'throw-once' && webglAttempts === 1) {
        throw new Error('Transient WebGL2 error')
      }
    }

    dispose() {}
  }

  return { WebglAddon: FakeWebglAddon }
})

vi.mock('@xterm/addon-unicode11', () => {
  class FakeUnicode11Addon {
    activate() {}
    dispose() {}
  }

  return { Unicode11Addon: FakeUnicode11Addon }
})

vi.mock('@xterm/addon-search', () => {
  class FakeSearchAddon {
    activate() {}
    findNext() {
      return true
    }
    findPrevious() {
      return true
    }
    clearDecorations() {}
    dispose() {}
  }

  return { SearchAddon: FakeSearchAddon }
})

vi.mock('@xterm/addon-web-links', () => {
  class FakeWebLinksAddon {
    activate() {}
    dispose() {}
  }

  return { WebLinksAddon: FakeWebLinksAddon }
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function makeDescriptor(terminalId: string): TerminalDescriptor {
  return {
    terminalId,
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'SHOP-1054',
    provider: 'claudeCode',
    profileId: null,
    model: 'sonnet',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo',
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: true,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: 1000,
    startedAt: 1000,
    endedAt: null,
  }
}

function createFakeRealtime() {
  const subscribed = new Set<string>()
  const subscribeCalls: string[] = []
  const unsubscribeCalls: string[] = []
  const terminalListeners = new Map<string, Set<(chunk: TerminalOutputChunk) => void>>()
  const reconnectListeners = new Set<() => void>()

  const realtime = {
    isHubConnected: () => true,
    sendTerminalInput: vi.fn(async () => true),
    subscribeTerminal(terminalId: string, listener: (chunk: TerminalOutputChunk) => void) {
      subscribed.add(terminalId)
      subscribeCalls.push(terminalId)
      let set = terminalListeners.get(terminalId)

      if (!set) {
        set = new Set()
        terminalListeners.set(terminalId, set)
      }

      set.add(listener)

      return () => {
        set.delete(listener)

        if (set.size === 0) {
          terminalListeners.delete(terminalId)
          subscribed.delete(terminalId)
          unsubscribeCalls.push(terminalId)
        }
      }
    },
    onReconnected(listener: () => void) {
      reconnectListeners.add(listener)
      return () => {
        reconnectListeners.delete(listener)
      }
    },
  } as unknown as Realtime

  const emitChunk = (chunk: TerminalOutputChunk) => {
    terminalListeners.get(chunk.terminalId)?.forEach((listener) => listener(chunk))
  }

  return { realtime, subscribed, subscribeCalls, unsubscribeCalls, emitChunk }
}

function makeSizedContainer(): HTMLDivElement {
  const container = document.createElement('div')
  Object.defineProperty(container, 'clientWidth', { configurable: true, value: 900 })
  Object.defineProperty(container, 'clientHeight', { configurable: true, value: 320 })
  document.body.appendChild(container)
  return container
}

describe('B16 UTF-8 byte-based overlap slicing', () => {
  it('slices Vietnamese, box-drawing, and emoji chunks by UTF-8 bytes where JS string .slice() corrupts output', () => {
    // Exact Vietnamese sentence ("Correct result: mapping complete") encoded via ASCII escapes for EnglishOnlyCodeTest.
    const vietnamesePrefix = 'K\u1EBET '
    const vietnameseSuffix = 'QU\u1EA2 \u0110\u00DANG: \u00E1nh x\u1EA1 ho\u00E0n t\u1EA5t'
    const fullVietnamese = vietnamesePrefix + vietnameseSuffix
    const prefixBytes = new TextEncoder().encode(vietnamesePrefix).byteLength
    expect(prefixBytes).toBe(6)
    expect(vietnamesePrefix.length).toBe(4)

    // JS string .slice() using the server's UTF-8 byte offset (6) silently drops "QU".
    expect(fullVietnamese.slice(prefixBytes)).not.toBe(vietnameseSuffix)
    // TextEncoder/TextDecoder byte slicing preserves the exact non-overlapping suffix.
    expect(sliceUtf8Overlap(fullVietnamese, 0, prefixBytes)).toBe(vietnameseSuffix)

    // Box-drawing characters are 3 UTF-8 bytes each.
    const boxChunk = '\u250C\u2500\u2500\u2510ok'
    expect(boxChunk.slice(6)).toBe('')
    expect(sliceUtf8Overlap(boxChunk, 0, 6)).toBe('\u2500\u2510ok')

    // 4-byte emoji characters (2 UTF-16 code units each).
    const emojiChunk = '\u{1F680}\u{1F525}done'
    expect(emojiChunk.slice(4)).toBe('done')
    expect(sliceUtf8Overlap(emojiChunk, 0, 4)).toBe('\u{1F525}done')
  })
})

describe('TerminalSession & TerminalPool', () => {
  beforeEach(() => {
    mockTerminals.length = 0
    fitCalls = 0
    nextFitSize = { cols: 100, rows: 30 }
    webglMode = 'ok'
    softwareWebgl = false
    webglAttempts = 0
    contextLossHandlers.length = 0
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('activates Unicode 11, coalesces output per rAF, detects offset gaps, and resyncs on >512 KB backpressure', async () => {
    vi.useFakeTimers()
    const fetchUrls: string[] = []
    const descriptor = makeDescriptor('term-1')

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        fetchUrls.push(url)

        if (url.includes('afterOffset=16')) {
          return Promise.resolve(
            json({
              terminal: descriptor,
              scrollback: 'gap-fill!',
              startOffset: 0,
              endOffset: 25,
              truncated: false,
            }),
          )
        }

        if (fetchUrls.length >= 3) {
          return Promise.resolve(
            json({
              terminal: descriptor,
              scrollback: 'fresh-tail',
              startOffset: 1000,
              endOffset: 1010,
              truncated: true,
            }),
          )
        }

        return Promise.resolve(
          json({
            terminal: descriptor,
            scrollback: 'init:',
            startOffset: 0,
            endOffset: 5,
            truncated: false,
          }),
        )
      }),
    )

    const { realtime, emitChunk } = createFakeRealtime()
    const session = new TerminalSession({ terminalId: 'term-1', realtime })
    const container = makeSizedContainer()
    session.attach(container)
    session.setActive(true)

    expect(mockTerminals[0]?.unicode.activeVersion).toBe('11')
    expect(fetchUrls[0]).toBe(`/api/terminals/term-1?tailBytes=${TERMINAL_TAIL_BYTES}`)

    await vi.advanceTimersByTimeAsync(0)
    expect(mockTerminals[0]?.writes).toEqual(['init:'])

    // Two chunks arriving within one animation frame coalesce into a single term.write().
    emitChunk({ terminalId: 'term-1', data: 'alpha', startOffset: 5, endOffset: 10 })
    emitChunk({ terminalId: 'term-1', data: ' beta!', startOffset: 10, endOffset: 16 })
    expect(mockTerminals[0]?.writes).toEqual(['init:'])

    await vi.advanceTimersByTimeAsync(20)
    expect(mockTerminals[0]?.writes).toEqual(['init:', 'alpha beta!'])

    // Gap detected (startOffset 25 > lastOffset 16): immediately requests snapshot with afterOffset=16.
    emitChunk({ terminalId: 'term-1', data: 'after-gap', startOffset: 25, endOffset: 34 })
    await vi.advanceTimersByTimeAsync(20)
    expect(fetchUrls[1]).toBe(`/api/terminals/term-1?afterOffset=16&tailBytes=${TERMINAL_TAIL_BYTES}`)
    expect(mockTerminals[0]?.writes).toEqual(['init:', 'alpha beta!', 'gap-fill!', 'after-gap'])

    // Overflow (> 512 KB queued before rAF): drops stale queue and fetches a fresh 512 KB tail snapshot.
    const huge = 'X'.repeat(TERMINAL_QUEUE_HIGH_WATER_BYTES + 1024)
    emitChunk({ terminalId: 'term-1', data: huge, startOffset: 34, endOffset: 34 + huge.length })
    await vi.advanceTimersByTimeAsync(20)

    expect(fetchUrls[2]).toBe(`/api/terminals/term-1?tailBytes=${TERMINAL_TAIL_BYTES}`)
    expect(mockTerminals[0]?.resets).toBe(1)
    expect(mockTerminals[0]?.writes[mockTerminals[0]!.writes.length - 1]).toBe('fresh-tail')

    session.dispose()
  })

  it('evicts the least-recently-used terminal when pool exceeds 3 live instances and re-fetches on reopen', async () => {
    const fetchUrls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        fetchUrls.push(url)
        const match = /\/api\/terminals\/([^?]+)/.exec(url)
        const id = match?.[1] ?? 'unknown'
        return Promise.resolve(
          json({
            terminal: makeDescriptor(id),
            scrollback: `snap-${id}`,
            startOffset: 0,
            endOffset: (`snap-${id}`).length,
            truncated: false,
          }),
        )
      }),
    )

    const { realtime, subscribed, subscribeCalls, unsubscribeCalls } = createFakeRealtime()
    const pool = new TerminalPool(MAX_LIVE_TERMINALS)
    expect(MAX_LIVE_TERMINALS).toBe(3)

    const container = makeSizedContainer()
    const activateTab = (id: string) => {
      for (const existingId of pool.ids()) {
        const s = pool.get(existingId)

        if (s && s.isActive()) {
          s.setActive(false)
          s.detach()
        }
      }

      const session = pool.acquire({ terminalId: id, realtime })
      session.attach(container)
      session.setActive(true)
      return session
    }

    const s1 = activateTab('t1')
    expect(Array.from(subscribed)).toEqual(['t1'])

    const s2 = activateTab('t2')
    expect(Array.from(subscribed)).toEqual(['t2'])

    const s3 = activateTab('t3')
    expect(Array.from(subscribed)).toEqual(['t3'])
    expect(pool.size()).toBe(3)
    expect(s1.isDisposed()).toBe(false)

    // Opening a 4th terminal evicts t1 (LRU) cleanly.
    const s4 = activateTab('t4')
    expect(pool.size()).toBe(3)
    expect(pool.ids()).toEqual(['t2', 't3', 't4'])
    expect(s1.isDisposed()).toBe(true)
    expect(s2.isDisposed()).toBe(false)
    expect(s3.isDisposed()).toBe(false)
    expect(s4.isDisposed()).toBe(false)
    expect(Array.from(subscribed)).toEqual(['t4'])
    expect(subscribeCalls).toEqual(['t1', 't2', 't3', 't4'])
    expect(unsubscribeCalls).toEqual(['t1', 't2', 't3'])

    // Reopening evicted t1 creates a fresh session, evicts t2, and fetches a fresh snapshot without afterOffset.
    const s1Reopened = activateTab('t1')
    expect(s1Reopened).not.toBe(s1)
    expect(s2.isDisposed()).toBe(true)
    expect(pool.ids()).toEqual(['t3', 't4', 't1'])
    expect(fetchUrls[fetchUrls.length - 1]).toBe(`/api/terminals/t1?tailBytes=${TERMINAL_TAIL_BYTES}`)

    pool.disposeAll()
  })

  it('maps split truecolor sequences to palette classes only on the DOM fallback', async () => {
    vi.useFakeTimers()
    webglMode = 'throw-always'
    const terminal = makeDescriptor('dom')
    const initial = '\x1b[1;38;2;255;0;0;48:2::0:0:255mone\x1b[0m'
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json({ terminal, scrollback: initial, startOffset: 0, endOffset: initial.length, truncated: false }))))
    const session = new TerminalSession({ terminalId: 'dom', realtime: null })
    session.attach(makeSizedContainer())
    session.setActive(true)
    await vi.advanceTimersByTimeAsync(30)
    let startOffset = initial.length
    for (const data of ['\x1b[38;2;12', '8;128;128mtwo\x1b[?2004h']) {
      session.receiveOutputChunk({ terminalId: 'dom', data, startOffset, endOffset: startOffset + data.length })
      startOffset += data.length
      await vi.advanceTimersByTimeAsync(30)
    }
    expect(mockTerminals[0]?.writes).toEqual(['\x1b[1;38;5;196;48;5;21mone\x1b[0m', '\x1b[38;5;244mtwo\x1b[?2004h'])
    session.dispose()
  })

  it('retries WebGL once on unavailability or context loss, falls back to DOM without throwing, logs diagnostic, and flags colorsLimited', () => {
    webglMode = 'throw-always'
    const diagnostics: string[] = []
    const session = new TerminalSession({
      terminalId: 'term-webgl',
      realtime: null,
      onDiagnostic: (note) => diagnostics.push(note),
    })

    const container = makeSizedContainer()
    expect(() => session.attach(container)).not.toThrow()
    // Initial attempt + 1 retry = 2 attempts before falling back cleanly.
    expect(webglAttempts).toBe(2)
    expect(session.getState().rendererMode).toBe('dom')
    expect(session.getState().colorsLimited).toBe(true)
    expect(diagnostics).toHaveLength(1)
    session.dispose()

    // Context loss path: initial load succeeds -> context lost -> retries once -> second context loss falls back to DOM.
    webglMode = 'ok'
    webglAttempts = 0
    const diagnostics2: string[] = []
    const session2 = new TerminalSession({
      terminalId: 'term-ctx-loss',
      realtime: null,
      onDiagnostic: (note) => diagnostics2.push(note),
    })
    session2.attach(container)
    expect(webglAttempts).toBe(1)
    expect(session2.getState().rendererMode).toBe('webgl')
    expect(session2.getState().colorsLimited).toBe(false)

    // First context loss retries WebGL once.
    contextLossHandlers[0]?.()
    expect(webglAttempts).toBe(2)
    expect(session2.getState().rendererMode).toBe('webgl')
    expect(session2.getState().colorsLimited).toBe(false)

    // Second context loss falls back cleanly to DOM and flags colorsLimited.
    contextLossHandlers[0]?.()
    expect(webglAttempts).toBe(2)
    expect(session2.getState().rendererMode).toBe('dom')
    expect(session2.getState().colorsLimited).toBe(true)
    expect(diagnostics2).toHaveLength(1)
    session2.dispose()
  })

  it('draws with the DOM straight away when WebGL would run on the CPU', () => {
    softwareWebgl = true
    const session = new TerminalSession({ terminalId: 'term-software', realtime: null })
    session.attach(makeSizedContainer())
    expect(webglAttempts).toBe(0)
    expect(session.getState().rendererMode).toBe('dom')
    expect(session.getState().colorsLimited).toBe(true)
    session.dispose()
  })

  it('batches keystrokes within one microtask, splits into 16 KB ordered chunks, uses connection.send, and never duplicates via REST on send error', async () => {
    const restCalls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        restCalls.push(url)
        return Promise.resolve(new Response(null, { status: 204 }))
      }),
    )

    // 1. Microtask batching + 16 KB chunk splitting.
    const sentChunks: string[] = []
    const session = new TerminalSession({
      terminalId: 'term-input',
      realtime: null,
      onInput: (_id, data) => {
        sentChunks.push(data)
      },
    })
    const container = makeSizedContainer()
    session.attach(container)

    mockTerminals[0]!.emitData('a')
    mockTerminals[0]!.emitData('b')
    mockTerminals[0]!.emitData('c')
    expect(sentChunks).toEqual([])

    await waitFor(() => expect(sentChunks).toEqual(['abc']))

    sentChunks.length = 0
    const big = 'A'.repeat(TERMINAL_INPUT_CHUNK_BYTES * 2 + 500)
    mockTerminals[0]!.emitData(big)
    await waitFor(() => expect(sentChunks).toHaveLength(3))
    expect(sentChunks.map((c) => c.length)).toEqual([TERMINAL_INPUT_CHUNK_BYTES, TERMINAL_INPUT_CHUNK_BYTES, 500])
    expect(splitInputIntoChunks(big).join('')).toBe(big)
    session.dispose()

    // 2. Realtime.sendTerminalInput uses connection.send and does NOT trigger REST fallback on send error when connected.
    let state = HubConnectionState.Connected
    const sendMock = vi.fn(async () => {
      throw new Error('transient frame failure')
    })
    const invokeMock = vi.fn(async () => undefined)
    const fakeConn = {
      get state() {
        return state
      },
      on: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn(),
      onclose: vi.fn(),
      send: sendMock,
      invoke: invokeMock,
    } as unknown as HubConnection

    const rt = new Realtime('/hubs/app', fakeConn)
    const sessionDirect = new TerminalSession({ terminalId: 'term-direct', realtime: rt })
    sessionDirect.attach(container)

    mockTerminals[mockTerminals.length - 1]!.emitData('hello')
    await waitFor(() => expect(sendMock).toHaveBeenCalledWith('SendTerminalInput', 'term-direct', 'hello'))
    expect(invokeMock).not.toHaveBeenCalledWith('SendTerminalInput', expect.anything(), expect.anything())
    expect(restCalls).toEqual([])

    // 3. When SignalR is disconnected, falls back to REST POST /api/terminals/{id}/input.
    state = HubConnectionState.Disconnected
    mockTerminals[mockTerminals.length - 1]!.emitData('offline-key')
    await waitFor(() => expect(restCalls).toContain('/api/terminals/term-direct/input'))

    sessionDirect.dispose()
  })

  it('calls fit at most once per animation frame and debounces onResize by 100 ms quiet time', async () => {
    vi.useFakeTimers()
    const observerCallbacks: ResizeObserverCallback[] = []

    class FakeResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        observerCallbacks.push(cb)
      }
      observe() {}
      disconnect() {}
    }

    vi.stubGlobal('ResizeObserver', FakeResizeObserver)

    const onResize = vi.fn()
    const session = new TerminalSession({ terminalId: 'term-resize', realtime: null, onResize })
    const container = makeSizedContainer()
    session.attach(container)

    // Initial attach schedules one fit.
    await vi.advanceTimersByTimeAsync(20)
    fitCalls = 0
    onResize.mockClear()

    // Trigger 10 rapid resize observer events within the same animation frame.
    nextFitSize = { cols: 140, rows: 40 }
    for (let i = 0; i < 10; i++) {
      observerCallbacks[0]?.([], {} as ResizeObserver)
    }

    await vi.advanceTimersByTimeAsync(20)
    expect(fitCalls).toBe(1)
    // Not sent yet before 100 ms quiet period.
    expect(onResize).not.toHaveBeenCalled()

    await vi.advanceTimersByTimeAsync(TERMINAL_RESIZE_DEBOUNCE_MS)
    expect(onResize).toHaveBeenCalledTimes(1)
    expect(onResize).toHaveBeenCalledWith('term-resize', 140, 40)

    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json({ terminal: makeDescriptor('term-resize'), scrollback: '', startOffset: 0, endOffset: 0, truncated: false }))))
    session.setActive(true)
    window.dispatchEvent(new Event('focus'))
    await vi.advanceTimersByTimeAsync(TERMINAL_RESIZE_DEBOUNCE_MS + 32)
    expect(onResize).toHaveBeenCalledTimes(2)
    expect(onResize).toHaveBeenLastCalledWith('term-resize', 140, 40)

    session.dispose()
  })

  it('suppresses intermediate onResize calls while an ancestor dock is dragging and sends one final resize on drag end', async () => {
    vi.useFakeTimers()
    const observerCallbacks: ResizeObserverCallback[] = []
    vi.stubGlobal(
      'ResizeObserver',
      class FakeResizeObserver {
        constructor(cb: ResizeObserverCallback) {
          observerCallbacks.push(cb)
        }
        observe() {}
        unobserve() {}
        disconnect() {}
      },
    )

    const onResize = vi.fn()
    const session = new TerminalSession({
      terminalId: 'term-drag-resize',
      realtime: null,
      onResize,
    })

    const dockAncestor = document.createElement('section')
    const container = makeSizedContainer()
    dockAncestor.appendChild(container)
    document.body.appendChild(dockAncestor)

    session.attach(container)
    await vi.advanceTimersByTimeAsync(20 + TERMINAL_RESIZE_DEBOUNCE_MS)
    onResize.mockClear()

    // Simulate a multi-step pointer drag spanning > 500 ms with data-dock-resizing="true".
    dockAncestor.dataset.dockResizing = 'true'

    for (let step = 1; step <= 5; step += 1) {
      nextFitSize = { cols: 100, rows: 30 + step * 3 }
      observerCallbacks[0]?.([], {} as ResizeObserver)
      await vi.advanceTimersByTimeAsync(150)
    }

    // Zero ResizeTerminal RPCs while dragging.
    expect(onResize).not.toHaveBeenCalled()

    // Release pointer: remove flag and emit dock-resize-end.
    delete dockAncestor.dataset.dockResizing
    window.dispatchEvent(new Event('kanbanshift:dock-resize-end'))
    await vi.advanceTimersByTimeAsync(20 + TERMINAL_RESIZE_DEBOUNCE_MS)

    expect(onResize).toHaveBeenCalledTimes(1)
    expect(onResize).toHaveBeenCalledWith('term-drag-resize', 100, 45)

    session.dispose()
  })

  it('deduplicates overlapping scrollback snapshots on re-activation instead of writing duplicate lines', async () => {
    vi.useFakeTimers()
    const descriptor = makeDescriptor('term-dedup')
    let callCount = 0

    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        callCount += 1

        if (callCount === 1) {
          return Promise.resolve(
            json({
              terminal: descriptor,
              scrollback: 'hello world\r\n',
              startOffset: 0,
              endOffset: 13,
              truncated: false,
            }),
          )
        }

        // Second hydration returns overlapping full buffer plus 4 new bytes.
        return Promise.resolve(
          json({
            terminal: descriptor,
            scrollback: 'hello world\r\nmore',
            startOffset: 0,
            endOffset: 17,
            truncated: false,
          }),
        )
      }),
    )

    const { realtime } = createFakeRealtime()
    const session = new TerminalSession({ terminalId: 'term-dedup', realtime })
    const container = makeSizedContainer()
    session.attach(container)
    session.setActive(true)
    await vi.advanceTimersByTimeAsync(0)
    expect(mockTerminals[0]?.writes).toEqual(['hello world\r\n'])

    session.setActive(false)
    session.setActive(true)
    await vi.advanceTimersByTimeAsync(0)
    expect(mockTerminals[0]?.writes).toEqual(['hello world\r\n', 'more'])

    session.dispose()
  })

  it('ticks TerminalElapsedClock ONLY while active and running', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-18T12:00:10Z'))
    const startedAt = new Date('2026-12-18T12:00:00Z').getTime()

    const { rerender } = render(
      createElement(TerminalElapsedClock, {
        startedAt,
        createdAt: startedAt,
        endedAt: null,
        isRunning: true,
        active: false,
      }),
    )

    expect(screen.getByText('00:10')).toBeInTheDocument()

    // While inactive, advancing 5 seconds must NOT tick the clock.
    act(() => {
      vi.advanceTimersByTime(5000)
    })
    expect(screen.getByText('00:10')).toBeInTheDocument()

    // Becoming active starts ticking once per second.
    rerender(
      createElement(TerminalElapsedClock, {
        startedAt,
        createdAt: startedAt,
        endedAt: null,
        isRunning: true,
        active: true,
      }),
    )
    act(() => {
      vi.advanceTimersByTime(1000)
    })
    expect(screen.getByText('00:16')).toBeInTheDocument()

    // Becoming inactive stops ticking again.
    rerender(
      createElement(TerminalElapsedClock, {
        startedAt,
        createdAt: startedAt,
        endedAt: null,
        isRunning: true,
        active: false,
      }),
    )
    act(() => {
      vi.advanceTimersByTime(4000)
    })
    expect(screen.getByText('00:16')).toBeInTheDocument()
  })
})
