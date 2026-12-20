import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ITheme } from '@xterm/xterm'
import type { Realtime } from '../../lib/realtime'
import type { TerminalDescriptor, TerminalOutputChunk } from '../../lib/terminals'
import { createCspDocumentOverride, readTerminalTheme } from './terminalTheme'
import { defaultTerminalPool } from './terminalPool'
import { TerminalView } from './TerminalView'

interface FakeTerminalInstance {
  options: { theme?: ITheme; fontFamily?: string; fontSize?: number; lineHeight?: number; scrollback?: number; cursorBlink?: boolean }
  cols: number
  rows: number
  writes: string[]
  pastes: string[]
  bracketedPasteMode: boolean
  resets: number
  clears: number
  scrolledToBottom: number
  focused: number
  disposed: boolean
  selection: string
  buffer: { active: { viewportY: number; baseY: number } }
  customKeyHandler: ((e: KeyboardEvent) => boolean) | null
  emitData: (data: string) => void
  emitScroll: () => void
}

const instances: FakeTerminalInstance[] = []
let fitCalls = 0
let nextFitSize: { cols: number; rows: number } = { cols: 100, rows: 30 }
let webglShouldFail = false
let searchFindNextCalls: Array<{ query: string; options?: unknown }> = []
let searchFindPreviousCalls: Array<{ query: string; options?: unknown }> = []
let searchClearCalls = 0
let searchShouldMatch = true

vi.mock('@xterm/xterm', () => {
  class FakeTerminal {
    options: { theme?: ITheme; fontFamily?: string; fontSize?: number; lineHeight?: number; scrollback?: number; cursorBlink?: boolean }
    unicode = { activeVersion: '6' }
    cols = 80
    rows = 24
    writes: string[] = []
    pastes: string[] = []
    bracketedPasteMode = false
    resets = 0
    clears = 0
    scrolledToBottom = 0
    focused = 0
    disposed = false
    selection = ''
    buffer = { active: { viewportY: 0, baseY: 0 } }
    customKeyHandler: ((e: KeyboardEvent) => boolean) | null = null
    private dataListeners: Array<(data: string) => void> = []
    private scrollListeners: Array<() => void> = []

    constructor(opts: { theme?: ITheme; fontFamily?: string; fontSize?: number; lineHeight?: number; scrollback?: number; cursorBlink?: boolean } = {}) {
      this.options = { ...opts }
      instances.push(this)
    }

    loadAddon(addon?: { activate?: (term: unknown) => void }) {
      addon?.activate?.(this)
    }

    open(container: HTMLElement) {
      const div = document.createElement('div')
      div.className = 'xterm'
      container.appendChild(div)
    }

    write(data: string) {
      this.writes.push(data)
    }

    paste(data: string) {
      this.pastes.push(data)
      this.emitData(this.bracketedPasteMode ? `\x1b[200~${data}\x1b[201~` : data)
    }

    reset() {
      this.resets += 1
    }

    clear() {
      this.clears += 1
    }

    scrollToBottom() {
      this.scrolledToBottom += 1
      this.buffer.active.viewportY = this.buffer.active.baseY
    }

    hasSelection() {
      return this.selection.length > 0
    }

    getSelection() {
      return this.selection
    }

    clearSelection() {
      this.selection = ''
    }

    attachCustomKeyEventHandler(handler: (e: KeyboardEvent) => boolean) {
      this.customKeyHandler = handler
    }

    focus() {
      this.focused += 1
    }

    onData(listener: (data: string) => void) {
      this.dataListeners.push(listener)
      return {
        dispose: () => {
          this.dataListeners = this.dataListeners.filter((l) => l !== listener)
        },
      }
    }

    onScroll(listener: () => void) {
      this.scrollListeners.push(listener)
      return {
        dispose: () => {
          this.scrollListeners = this.scrollListeners.filter((l) => l !== listener)
        },
      }
    }

    emitData(data: string) {
      for (const l of this.dataListeners) {
        l(data)
      }
    }

    emitScroll() {
      for (const l of this.scrollListeners) {
        l()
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
      const latest = instances[instances.length - 1]

      if (latest) {
        latest.cols = nextFitSize.cols
        latest.rows = nextFitSize.rows
      }
    }
    dispose() {}
  }

  return { FitAddon: FakeFitAddon }
})

vi.mock('@xterm/addon-webgl', () => {
  class FakeWebglAddon {
    onContextLoss() {
      return { dispose: () => undefined }
    }
    activate() {
      if (webglShouldFail) {
        throw new Error('WebGL disabled in test')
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
    findNext(query: string, options?: unknown) {
      searchFindNextCalls.push({ query, options })
      return searchShouldMatch
    }
    findPrevious(query: string, options?: unknown) {
      searchFindPreviousCalls.push({ query, options })
      return searchShouldMatch
    }
    clearDecorations() {
      searchClearCalls += 1
    }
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

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'DSDR-2471',
    provider: 'claudeCode',
    profileId: null,
    model: 'sonnet',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\DSDR-2471',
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
    startedAt: 1001,
    endedAt: null,
    ...over,
  }
}

function fakeRealtime() {
  const terminalListeners = new Map<string, Set<(chunk: TerminalOutputChunk) => void>>()
  const reconnectListeners = new Set<() => void>()

  const realtime = {
    subscribeTerminal(terminalId: string, listener: (chunk: TerminalOutputChunk) => void) {
      let set = terminalListeners.get(terminalId)

      if (!set) {
        set = new Set()
        terminalListeners.set(terminalId, set)
      }

      set.add(listener)
      return () => {
        set.delete(listener)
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
    act(() => {
      terminalListeners.get(chunk.terminalId)?.forEach((l) => l(chunk))
    })
  }

  const emitReconnected = () => {
    act(() => {
      reconnectListeners.forEach((l) => l())
    })
  }

  return { realtime, emitChunk, emitReconnected }
}

describe('readTerminalTheme', () => {
  beforeEach(() => {
    document.documentElement.classList.remove('dark')
    document.documentElement.style.cssText = ''
  })

  it('reads Warm Paper light tokens and switches to Warm Charcoal dark tokens when .dark toggles', () => {
    const light = readTerminalTheme()
    expect(light.background).toBe('#FFFFFF')
    expect(light.foreground).toBe('#1C1B18')
    expect(light.green).toBe('#2A7044')
    expect(light.red).toBe('#B4382F')
    expect(light.yellow).toBe('#8C5810')
    expect(light.cyan).toBe('#1F6F86')
    expect(light.blue).toBe('#4B4FC0')

    document.documentElement.classList.add('dark')
    const dark = readTerminalTheme()
    expect(dark.background).toBe('#292823')
    expect(dark.foreground).toBe('#F2EFE6')
    expect(dark.green).toBe('#7BC496')
    expect(dark.red).toBe('#F08A80')
    expect(dark.yellow).toBe('#E3B25C')
    expect(dark.cyan).toBe('#6CC3D9')
    expect(dark.blue).toBe('#8E92F0')
  })

  it('creates a Document proxy stamping the server CSP nonce onto dynamically created style elements', () => {
    expect(createCspDocumentOverride()).toBeNull()

    const meta = document.createElement('meta')
    meta.name = 'csp-nonce'
    meta.content = 'abc123nonce'
    document.head.appendChild(meta)

    try {
      const proxy = createCspDocumentOverride()
      expect(proxy).not.toBeNull()
      expect(proxy instanceof Document).toBe(true)

      const styleEl = proxy!.createElement('style')
      expect(styleEl.getAttribute('nonce')).toBe('abc123nonce')

      const divEl = proxy!.createElement('div')
      expect(divEl.getAttribute('nonce')).toBeNull()
    } finally {
      meta.remove()
    }
  })
})

describe('TerminalView', () => {
  beforeEach(() => {
    defaultTerminalPool.disposeAll()
    instances.length = 0
    fitCalls = 0
    nextFitSize = { cols: 100, rows: 30 }
    webglShouldFail = false
    searchFindNextCalls = []
    searchFindPreviousCalls = []
    searchClearCalls = 0
    searchShouldMatch = true
    document.documentElement.classList.remove('dark')
  })

  afterEach(() => {
    defaultTerminalPool.disposeAll()
    vi.unstubAllGlobals()
  })

  it('renders restored transcript text outside the emulator', async () => {
    const terminal = makeTerminal({ status: 'interrupted' })
    const transcript = [{ role: 'assistant', text: 'Saved reply' }]
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json({ terminal, transcript, scrollback: '', startOffset: 0, endOffset: 0, truncated: false }))))
    render(<TerminalView terminal={terminal} realtime={null} active onInput={vi.fn()} onResize={vi.fn()} />)
    expect(await screen.findByRole('region', { name: 'Read-only transcript' })).toHaveTextContent('Saved reply')
    expect(instances[0]?.writes).toEqual([])
  })

  it('replays scrollback on attach, appends live chunks without duplicates, replays on reconnect, and forwards keystrokes', async () => {
    const descriptor = makeTerminal()
    const { realtime, emitChunk, emitReconnected } = fakeRealtime()
    let snapshotCalls = 0

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        snapshotCalls += 1

        if (url.includes('afterOffset=12')) {
          return Promise.resolve(
            json({
              terminal: descriptor,
              scrollback: 'after-reconnect\r\n',
              startOffset: 0,
              endOffset: 30,
              truncated: true,
            }),
          )
        }

        return Promise.resolve(
          json({
            terminal: descriptor,
            scrollback: 'hello ',
            startOffset: 0,
            endOffset: 6,
            truncated: false,
          }),
        )
      }),
    )

    const onInput = vi.fn()
    const onResize = vi.fn()
    render(
      <TerminalView
        terminal={descriptor}
        realtime={realtime}
        active
        onInput={onInput}
        onResize={onResize}
      />,
    )

    await waitFor(() => expect(instances[0]?.writes).toEqual(['hello ']))

    // Overlapping chunk (starts at offset 4, ends at 12) should only append non-overlapping suffix ("world\n").
    emitChunk({ terminalId: 'term-1', data: 'o world\n', startOffset: 4, endOffset: 12 })
    await waitFor(() => expect(instances[0]?.writes).toEqual(['hello ', 'world\n']))

    // Stale duplicate chunk is ignored.
    emitChunk({ terminalId: 'term-1', data: 'old', startOffset: 0, endOffset: 10 })
    await waitFor(() => expect(instances[0]?.writes).toEqual(['hello ', 'world\n']))

    // Keystrokes from xterm go to onInput on the microtask batch.
    act(() => {
      instances[0]?.emitData('y\r')
    })
    await waitFor(() => expect(onInput).toHaveBeenCalledWith('term-1', 'y\r'))

    // Reconnect replays scrollback and resets when truncated.
    emitReconnected()
    await waitFor(() => expect(snapshotCalls).toBe(2))
    expect(instances[0]?.resets).toBe(1)
    expect(instances[0]?.writes).toEqual(['hello ', 'world\n', 'after-reconnect\r\n'])
  })

  it('updates the xterm theme live when .dark toggles on documentElement', async () => {
    const descriptor = makeTerminal()
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ terminal: descriptor, scrollback: '', startOffset: 0, endOffset: 0, truncated: false }))),
    )

    render(
      <TerminalView
        terminal={descriptor}
        realtime={null}
        active
        onInput={vi.fn()}
        onResize={vi.fn()}
      />,
    )

    await waitFor(() => expect(instances).toHaveLength(1))
    expect(instances[0]?.options.theme?.background).toBe('#FFFFFF')

    act(() => {
      document.documentElement.classList.add('dark')
    })

    await waitFor(() => expect(instances[0]?.options.theme?.background).toBe('#292823'))
  })

  it('fits on ResizeObserver and notifies backend resize when cols or rows change', async () => {
    let observerCallback: ResizeObserverCallback | null = null

    class FakeResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        observerCallback = cb
      }
      observe() {}
      disconnect() {}
    }

    vi.stubGlobal('ResizeObserver', FakeResizeObserver)
    const descriptor = makeTerminal()
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ terminal: descriptor, scrollback: '', startOffset: 0, endOffset: 0, truncated: false }))),
    )

    const onResize = vi.fn()
    render(
      <TerminalView
        terminal={descriptor}
        realtime={null}
        active
        onInput={vi.fn()}
        onResize={onResize}
      />,
    )

    const host = screen.getByRole('region', { name: 'Terminal for DSDR-2471' })
    Object.defineProperty(host, 'clientWidth', { configurable: true, value: 800 })
    Object.defineProperty(host, 'clientHeight', { configurable: true, value: 300 })

    nextFitSize = { cols: 112, rows: 32 }
    act(() => {
      observerCallback?.([], {} as ResizeObserver)
    })

    await waitFor(() => expect(fitCalls).toBeGreaterThan(0))
    await waitFor(() => expect(onResize).toHaveBeenCalledWith('term-1', 112, 32))
  })

  it('shows read-only review notice for review terminals and hides it for writable terminals', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(json({ terminal: makeTerminal(), scrollback: '', startOffset: 0, endOffset: 0, truncated: false })),
      ),
    )

    const { rerender } = render(
      <TerminalView
        terminal={makeTerminal({ holdsWorkspaceLease: true, isReadOnly: false })}
        realtime={null}
        active
        onInput={vi.fn()}
        onResize={vi.fn()}
      />,
    )

    expect(screen.queryByText(/Read-only review session/)).not.toBeInTheDocument()

    rerender(
      <TerminalView
        terminal={makeTerminal({
          terminalId: 'term-review',
          provider: 'codex',
          role: 'review',
          isReadOnly: true,
          permissionMode: 'readOnly',
          holdsWorkspaceLease: false,
        })}
        realtime={null}
        active
        onInput={vi.fn()}
        onResize={vi.fn()}
      />,
    )

    expect(screen.getByText(/Read-only review session/)).toBeInTheDocument()
  })

  it('supports Ctrl+Shift+F SearchAddon bar (findNext, findPrevious, Esc returns focus), Jump to bottom, dock shortcut passthrough, and clipboard shortcuts', async () => {
    const writeText = vi.fn(async () => undefined)
    const readText = vi.fn(async () => 'git status\r')
    vi.stubGlobal('navigator', { clipboard: { writeText, readText } })
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(
          json({
            terminal: makeTerminal({ model: 'claude-opus-4-6', effort: 'high' }),
            scrollback: '',
            startOffset: 0,
            endOffset: 0,
            truncated: false,
          }),
        ),
      ),
    )

    const onInput = vi.fn()
    const actionsRef: { current: import('./TerminalSurface').TerminalSurfaceActions | null } = { current: null }

    render(
      <TerminalView
        terminal={makeTerminal({ model: 'claude-opus-4-6', effort: 'high' })}
        realtime={null}
        active
        actionsRef={actionsRef}
        onInput={onInput}
        onResize={vi.fn()}
      />,
    )

    await waitFor(() => expect(instances).toHaveLength(1))
    expect(instances[0]?.options.fontSize).toBe(13)
    expect(instances[0]?.options.lineHeight).toBe(1.35)
    expect(instances[0]?.options.scrollback).toBe(10000)

    // Imperative clear via surface actionsRef works.
    actionsRef.current?.clear()
    expect(instances[0]?.clears).toBe(1)

    // Ctrl+Shift+F opens search bar, typing queries SearchAddon.findNext, Shift+Enter calls findPrevious, Esc closes & returns focus to xterm.
    fireEvent.keyDown(window, { key: 'F', ctrlKey: true, shiftKey: true })
    const searchInput = await screen.findByRole('textbox', { name: 'Find in terminal' })
    fireEvent.change(searchInput, { target: { value: 'error' } })
    expect(searchFindNextCalls.at(-1)?.query).toBe('error')

    fireEvent.keyDown(searchInput, { key: 'Enter', shiftKey: true })
    expect(searchFindPreviousCalls.at(-1)?.query).toBe('error')

    const focusBeforeEsc = instances[0]!.focused
    fireEvent.keyDown(searchInput, { key: 'Escape' })
    expect(screen.queryByRole('search', { name: 'Search terminal' })).not.toBeInTheDocument()
    expect(searchClearCalls).toBeGreaterThanOrEqual(1)
    expect(instances[0]!.focused).toBe(focusBeforeEsc + 1)

    // Scrolling up surfaces floating Jump to bottom button.
    act(() => {
      instances[0]!.buffer.active = { viewportY: 10, baseY: 50 }
      instances[0]!.emitScroll()
    })
    fireEvent.click(screen.getByRole('button', { name: 'Jump to bottom' }))
    expect(instances[0]?.scrolledToBottom).toBe(1)

    // Dock shortcuts (Ctrl+Shift+F, Alt+1..9, Alt+`) pass through xterm's custom key handler without sending to PTY.
    const handler = instances[0]!.customKeyHandler!
    expect(handler(new KeyboardEvent('keydown', { key: 'F', ctrlKey: true, shiftKey: true }))).toBe(false)
    expect(handler(new KeyboardEvent('keydown', { key: '3', altKey: true }))).toBe(false)
    expect(handler(new KeyboardEvent('keydown', { key: '`', altKey: true }))).toBe(false)

    // Ctrl+C sends SIGINT when nothing selected; copies selection when text is selected.
    expect(handler(new KeyboardEvent('keydown', { key: 'c', ctrlKey: true }))).toBe(true)

    instances[0]!.selection = 'selected output'
    expect(handler(new KeyboardEvent('keydown', { key: 'c', ctrlKey: true }))).toBe(false)
    expect(writeText).toHaveBeenCalledWith('selected output')

    // Ctrl+Shift+V calls preventDefault() and pastes via term.paste(text) exactly once.
    const pasteEvent = new KeyboardEvent('keydown', { key: 'V', ctrlKey: true, shiftKey: true, cancelable: true })
    expect(handler(pasteEvent)).toBe(false)
    expect(pasteEvent.defaultPrevented).toBe(true)
    await waitFor(() => expect(onInput).toHaveBeenCalledWith('term-1', 'git status\r'))
    expect(instances[0]?.pastes).toEqual(['git status\r'])
  })

  it('routes Ctrl+Shift+V, Ctrl+V, and right-click through term.paste once with bracketed paste and passes Ctrl+V image fallback (B15)', async () => {
    let clipboardText = 'line one\nline two'
    const readText = vi.fn(async () => clipboardText)
    vi.stubGlobal('navigator', { clipboard: { readText, writeText: vi.fn(async () => undefined) } })
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ terminal: makeTerminal(), scrollback: '', startOffset: 0, endOffset: 0, truncated: false }))),
    )

    const onInput = vi.fn()
    render(<TerminalView terminal={makeTerminal()} realtime={null} active onInput={onInput} onResize={vi.fn()} />)

    await waitFor(() => expect(instances).toHaveLength(1))
    const term = instances[0]!
    term.bracketedPasteMode = true
    const handler = term.customKeyHandler!

    // 1. Ctrl+Shift+V prevents default and sends bracketed paste once via term.paste.
    const ctrlShiftV = new KeyboardEvent('keydown', { key: 'V', ctrlKey: true, shiftKey: true, cancelable: true })
    expect(handler(ctrlShiftV)).toBe(false)
    expect(ctrlShiftV.defaultPrevented).toBe(true)
    await waitFor(() => expect(onInput).toHaveBeenCalledTimes(1))
    expect(onInput).toHaveBeenLastCalledWith('term-1', '\x1b[200~line one\nline two\x1b[201~')

    // Ctrl+Shift+C also calls preventDefault().
    const ctrlShiftC = new KeyboardEvent('keydown', { key: 'C', ctrlKey: true, shiftKey: true, cancelable: true })
    expect(handler(ctrlShiftC)).toBe(false)
    expect(ctrlShiftC.defaultPrevented).toBe(true)

    // 2. Ctrl+V with text prevents default and sends bracketed paste once via term.paste.
    const ctrlVText = new KeyboardEvent('keydown', { key: 'v', ctrlKey: true, cancelable: true })
    expect(handler(ctrlVText)).toBe(false)
    expect(ctrlVText.defaultPrevented).toBe(true)
    await waitFor(() => expect(onInput).toHaveBeenCalledTimes(2))
    expect(onInput).toHaveBeenLastCalledWith('term-1', '\x1b[200~line one\nline two\x1b[201~')

    // 3. Right-click context menu with no selection pastes via term.paste once.
    const region = screen.getByRole('region', { name: 'Terminal for DSDR-2471' })
    fireEvent.contextMenu(region)
    await waitFor(() => expect(onInput).toHaveBeenCalledTimes(3))
    expect(onInput).toHaveBeenLastCalledWith('term-1', '\x1b[200~line one\nline two\x1b[201~')
    expect(term.pastes).toEqual(['line one\nline two', 'line one\nline two', 'line one\nline two'])

    // 4. Ctrl+V when clipboard has an image (empty text) forwards \x16 to PTY.
    clipboardText = ''
    const ctrlVImage = new KeyboardEvent('keydown', { key: 'v', ctrlKey: true, cancelable: true })
    expect(handler(ctrlVImage)).toBe(false)
    await waitFor(() => expect(onInput).toHaveBeenCalledTimes(4))
    expect(onInput).toHaveBeenLastCalledWith('term-1', '\x16')

    // 5. Shift+Insert remains unhandled so xterm handles native paste.
    expect(handler(new KeyboardEvent('keydown', { key: 'Insert', shiftKey: true }))).toBe(true)
  })

  it('reconciles a stale Stopped descriptor against a running snapshot and suppresses onData on stopped terminals', async () => {
    const staleStopped = makeTerminal({ provider: 'codex', status: 'stopped', endedAt: null })
    const liveRunning = makeTerminal({ provider: 'codex', status: 'running', endedAt: null })
    const onTerminalSync = vi.fn()
    const onInput = vi.fn()

    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(json({ terminal: liveRunning, scrollback: 'OpenAI Codex (v0.175.0)\r\n', startOffset: 0, endOffset: 25, truncated: false })),
      ),
    )

    const { rerender } = render(
      <TerminalView
        terminal={staleStopped}
        realtime={null}
        active
        onInput={onInput}
        onResize={vi.fn()}
        onTerminalSync={onTerminalSync}
      />,
    )

    await waitFor(() =>
      expect(onTerminalSync).toHaveBeenCalledWith(expect.objectContaining({ terminalId: 'term-1', status: 'running' })),
    )

    // When the terminal actually stops, xterm mouse/key emissions must not spam onInput.
    const trulyStopped = makeTerminal({ provider: 'codex', status: 'stopped', endedAt: 5000 })
    rerender(
      <TerminalView
        terminal={trulyStopped}
        realtime={null}
        active
        onInput={onInput}
        onResize={vi.fn()}
        onTerminalSync={onTerminalSync}
      />,
    )
    act(() => {
      instances[0]?.emitData('\x1b[<35;10;10M')
    })
    expect(onInput).not.toHaveBeenCalled()
  })

  it('subscribes ONLY while active and reports colorsLimited when WebGL falls back to DOM', async () => {
    webglShouldFail = true
    const descriptor = makeTerminal({ terminalId: 'term-fallback' })
    const subscribeCalls: string[] = []
    const unsubscribeCalls: string[] = []
    const onSessionStateChange = vi.fn()
    const realtime = {
      subscribeTerminal(id: string) {
        subscribeCalls.push(id)
        return () => {
          unsubscribeCalls.push(id)
        }
      },
      onReconnected() {
        return () => undefined
      },
    } as unknown as Realtime

    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(json({ terminal: descriptor, scrollback: '', startOffset: 0, endOffset: 0, truncated: false })),
      ),
    )

    const { rerender } = render(
      <TerminalView
        terminal={descriptor}
        realtime={realtime}
        active={false}
        onInput={vi.fn()}
        onResize={vi.fn()}
        onSessionStateChange={onSessionStateChange}
      />,
    )

    // Inactive tab must neither create xterm nor subscribe to SignalR terminalOutput.
    expect(instances).toHaveLength(0)
    expect(subscribeCalls).toEqual([])

    rerender(
      <TerminalView
        terminal={descriptor}
        realtime={realtime}
        active
        onInput={vi.fn()}
        onResize={vi.fn()}
        onSessionStateChange={onSessionStateChange}
      />,
    )

    await waitFor(() => expect(subscribeCalls).toEqual(['term-fallback']))
    await waitFor(() =>
      expect(onSessionStateChange).toHaveBeenCalledWith(expect.objectContaining({ colorsLimited: true })),
    )

    // Switching away immediately calls UnsubscribeTerminal.
    rerender(
      <TerminalView
        terminal={descriptor}
        realtime={realtime}
        active={false}
        onInput={vi.fn()}
        onResize={vi.fn()}
        onSessionStateChange={onSessionStateChange}
      />,
    )
    expect(unsubscribeCalls).toEqual(['term-fallback'])
  })
})
