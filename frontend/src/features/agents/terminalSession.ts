import { FitAddon } from '@xterm/addon-fit'
import { SearchAddon, type ISearchOptions } from '@xterm/addon-search'
import { Unicode11Addon } from '@xterm/addon-unicode11'
import { WebLinksAddon } from '@xterm/addon-web-links'
import { WebglAddon } from '@xterm/addon-webgl'
import { Terminal, type IDisposable } from '@xterm/xterm'
import '@xterm/xterm/css/xterm.css'
import type { Realtime } from '../../lib/realtime'
import { TerminalPalette } from './terminalPalette'
import {
  DEFAULT_TERMINAL_TAIL_BYTES,
  getTerminalSnapshot,
  sendTerminalInput,
  type TerminalDescriptor,
  type TerminalOutputChunk,
  type TerminalSnapshot,
} from './terminalApi'
import {
  createCspDocumentOverride,
  ensureGlobalStyleNonce,
  observeDocumentTheme,
  readTerminalFontFamily,
  readTerminalTheme,
} from './terminalTheme'

export const TERMINAL_TAIL_BYTES = DEFAULT_TERMINAL_TAIL_BYTES
export const TERMINAL_QUEUE_HIGH_WATER_BYTES = 512 * 1024
export const TERMINAL_INPUT_CHUNK_BYTES = 16 * 1024
export const TERMINAL_RESIZE_DEBOUNCE_MS = 100
export const MIN_TERMINAL_FIT_WIDTH = 120
export const MIN_TERMINAL_FIT_HEIGHT = 60

const MAX_TRANSIENT_FIT_RETRIES = 6
// ASCII-escaped Vietnamese glyph probe so JetBrains Mono loads both latin and vietnamese unicode-range subsets.
const TERMINAL_FONT_PROBE_TEXT = 'ABC 0123 Ti\u1EBFng Vi\u1EC7t \u0111\u01A1\u01B0\u0103\u00E2'

const MAX_DIAGNOSTIC_NOTES = 50
const diagnosticNotes: string[] = []

const utf8Encoder = new TextEncoder()
const utf8Decoder = new TextDecoder('utf-8', { fatal: false })

export type TerminalRendererMode = 'webgl' | 'dom'

export interface TerminalSessionState {
  readonly colorsLimited: boolean
  readonly rendererMode: TerminalRendererMode
  readonly isScrolledUp: boolean
  readonly snapshotError: string | null
  readonly transcript: TerminalSnapshot['transcript']
  readonly diagnosticNote: string | null
}

export const DEFAULT_TERMINAL_SESSION_STATE: TerminalSessionState = Object.freeze({
  colorsLimited: false,
  rendererMode: 'webgl',
  isScrolledUp: false,
  snapshotError: null,
  transcript: null,
  diagnosticNote: null,
})

export interface TerminalSessionOptions {
  terminalId: string
  cols?: number
  rows?: number
  realtime: Realtime | null
  onInput?: (terminalId: string, data: string) => void | Promise<void>
  onResize?: (terminalId: string, cols: number, rows: number) => void
  onDiagnostic?: (note: string) => void
  isProcessActive?: () => boolean
  onSnapshotTerminal?: (terminal: TerminalDescriptor) => void
}

export function getTerminalDiagnostics(): readonly string[] {
  return diagnosticNotes
}

export function clearTerminalDiagnostics(): void {
  diagnosticNotes.length = 0
}

function recordDiagnostic(note: string, callback?: (note: string) => void): void {
  diagnosticNotes.push(note)

  if (diagnosticNotes.length > MAX_DIAGNOSTIC_NOTES) {
    diagnosticNotes.splice(0, diagnosticNotes.length - MAX_DIAGNOSTIC_NOTES)
  }

  if (typeof console !== 'undefined' && typeof console.info === 'function') {
    console.info(`[TerminalSession] ${note}`)
  }

  callback?.(note)
}

/**
 * Slices an overlapping terminal output chunk using UTF-8 byte offsets (B16),
 * never JS UTF-16 code unit indices.
 */
export function sliceUtf8Overlap(data: string, chunkStartOffset: number, lastOffset: number): string {
  if (chunkStartOffset >= lastOffset || data.length === 0) {
    return data
  }

  const overlapBytes = lastOffset - chunkStartOffset

  if (overlapBytes <= 0) {
    return data
  }

  const encoded = utf8Encoder.encode(data)

  if (overlapBytes >= encoded.byteLength) {
    return ''
  }

  let startByte = overlapBytes

  while (startByte < encoded.byteLength && (encoded[startByte]! & 0xc0) === 0x80) {
    startByte += 1
  }

  if (startByte >= encoded.byteLength) {
    return ''
  }

  return utf8Decoder.decode(encoded.subarray(startByte))
}

/**
 * Splits a batched terminal input string into ordered chunks of at most `maxBytes` UTF-8 bytes
 * without breaking UTF-16 surrogate pairs.
 */
export function splitInputIntoChunks(data: string, maxBytes = TERMINAL_INPUT_CHUNK_BYTES): string[] {
  if (data.length === 0) {
    return []
  }

  const limit = Math.max(4, maxBytes)

  if (utf8Encoder.encode(data).byteLength <= limit) {
    return [data]
  }

  const chunks: string[] = []
  let start = 0
  let byteCount = 0

  for (let i = 0; i < data.length; ) {
    const codePoint = data.codePointAt(i)!
    const charUnits = codePoint > 0xffff ? 2 : 1
    const charBytes = codePoint <= 0x7f ? 1 : codePoint <= 0x7ff ? 2 : codePoint <= 0xffff ? 3 : 4

    if (byteCount + charBytes > limit && i > start) {
      chunks.push(data.slice(start, i))
      start = i
      byteCount = 0
    }

    byteCount += charBytes
    i += charUnits
  }

  if (start < data.length) {
    chunks.push(data.slice(start))
  }

  return chunks
}

/**
 * Sends a single terminal input chunk over SignalR (`connection.send`) when connected,
 * falling back to REST ONLY when SignalR is currently disconnected.
 */
export async function sendTerminalInputChunk(
  realtime: Realtime | null,
  terminalId: string,
  chunk: string,
): Promise<void> {
  if (realtime) {
    const connected =
      typeof realtime.isHubConnected === 'function' ? realtime.isHubConnected() : true

    if (connected) {
      const handledByHub = await realtime.sendTerminalInput(terminalId, chunk)

      if (handledByHub) {
        return
      }
    }
  }

  await sendTerminalInput(terminalId, chunk).catch(() => undefined)
}

function scheduleAnimationFrame(cb: () => void): { id: number; usedTimeout: boolean } {
  if (typeof window !== 'undefined' && typeof window.requestAnimationFrame === 'function') {
    return { id: window.requestAnimationFrame(cb), usedTimeout: false }
  }

  return { id: globalThis.setTimeout(cb, 16) as unknown as number, usedTimeout: true }
}

function cancelScheduledAnimationFrame(handle: { id: number; usedTimeout: boolean } | null): void {
  if (!handle) {
    return
  }

  if (!handle.usedTimeout && typeof window !== 'undefined' && typeof window.cancelAnimationFrame === 'function') {
    window.cancelAnimationFrame(handle.id)
    return
  }

  globalThis.clearTimeout(handle.id)
}

/**
 * Imperative terminal engine outside React.
 * Owns the xterm.js instance, WebGL/Unicode11/Search/WebLinks/Fit addons, UTF-8 byte offset tracking,
 * active-only SignalR streaming, rAF output coalescing with 512 KB backpressure resync,
 * microtask-batched 16 KB input, and rAF-throttled fit with 100 ms debounced resize.
 */
export class TerminalSession {
  readonly terminalId: string

  private readonly hostElement: HTMLDivElement
  private readonly term: Terminal
  private readonly palette = new TerminalPalette()
  private readonly fitAddon: FitAddon
  private readonly unicode11Addon: Unicode11Addon
  private readonly searchAddon: SearchAddon
  private readonly webLinksAddon: WebLinksAddon
  private readonly dataDisposable: IDisposable
  private readonly scrollDisposable: IDisposable | null
  private readonly stopThemeObserver: () => void

  private webglAddon: WebglAddon | null = null
  private webglContextLossDisposable: IDisposable | null = null
  private webglRetries = 0

  private realtime: Realtime | null
  private onInput?: (terminalId: string, data: string) => void | Promise<void>
  private onResize?: (terminalId: string, cols: number, rows: number) => void
  private onDiagnostic?: (note: string) => void
  private isProcessActive?: () => boolean
  private onSnapshotTerminal?: (terminal: TerminalDescriptor) => void
  private statusResyncInFlight = false

  private opened = false
  private attachedContainer: HTMLElement | null = null
  private active = false
  private disposed = false

  private hydrated = false
  private hydrationToken = 0
  private lastOffset = 0
  private pendingHydrationChunks: TerminalOutputChunk[] = []
  private queuedChunks: string[] = []
  private queuedBytes = 0
  private outputFlushHandle: { id: number; usedTimeout: boolean } | null = null

  private fitHandle: { id: number; usedTimeout: boolean } | null = null
  private transientFitRetries = 0
  private fontsWatched = false
  private resizeTimer: ReturnType<typeof setTimeout> | null = null
  private pendingResize: { cols: number; rows: number } | null = null
  private lastSize: { cols: number; rows: number }
  private resizeObserver: ResizeObserver | null = null
  private readonly onWindowResize: () => void
  private readonly onFontsLoaded: () => void

  private pendingInput = ''
  private inputFlushScheduled = false
  private inputSendChain: Promise<void> = Promise.resolve()

  private unsubscribeOutput: (() => void) | null = null
  private offReconnected: (() => void) | null = null

  private state: TerminalSessionState = DEFAULT_TERMINAL_SESSION_STATE
  private readonly stateListeners = new Set<() => void>()

  constructor(options: TerminalSessionOptions) {
    this.terminalId = options.terminalId
    this.realtime = options.realtime
    this.onInput = options.onInput
    this.onResize = options.onResize
    this.onDiagnostic = options.onDiagnostic
    this.isProcessActive = options.isProcessActive
    this.onSnapshotTerminal = options.onSnapshotTerminal
    this.lastSize = {
      cols: options.cols ?? 80,
      rows: options.rows ?? 24,
    }

    ensureGlobalStyleNonce()
    const documentOverride = createCspDocumentOverride()

    this.hostElement = document.createElement('div')
    this.hostElement.className = 'h-full w-full min-h-0 min-w-0'

    this.term = new Terminal({
      allowProposedApi: true,
      theme: readTerminalTheme(),
      fontFamily: readTerminalFontFamily(),
      fontSize: 13.5,
      lineHeight: 1.35,
      cursorBlink: true,
      scrollback: 10000,
      convertEol: false,
      ...(documentOverride ? { documentOverride } : {}),
    })

    this.fitAddon = new FitAddon()
    this.unicode11Addon = new Unicode11Addon()
    this.searchAddon = new SearchAddon()
    this.webLinksAddon = new WebLinksAddon((_event, uri) => {
      if (/^https?:\/\//i.test(uri) && typeof window !== 'undefined') {
        window.open(uri, '_blank', 'noopener,noreferrer')
      }
    })

    this.term.loadAddon(this.fitAddon)
    this.term.loadAddon(this.unicode11Addon)

    if (this.term.unicode) {
      try {
        this.term.unicode.activeVersion = '11'
      } catch {
        // Ignore if mocked Terminal exposes read-only unicode stub.
      }
    }

    this.term.loadAddon(this.searchAddon)
    this.term.loadAddon(this.webLinksAddon)

    this.installKeyHandler()

    this.dataDisposable = this.term.onData((data) => {
      this.enqueueInput(data)
    })

    this.scrollDisposable =
      typeof this.term.onScroll === 'function' ? this.term.onScroll(() => this.updateScrollState()) : null

    this.stopThemeObserver = observeDocumentTheme(() => {
      if (!this.disposed) {
        this.term.options.theme = readTerminalTheme()
      }
    })

    this.onWindowResize = () => {
      this.transientFitRetries = 0
      this.scheduleFit()
    }

    this.onFontsLoaded = () => {
      this.refreshTerminalFonts()
    }
  }

  getState(): TerminalSessionState {
    return this.state
  }

  subscribeState(listener: () => void): () => void {
    this.stateListeners.add(listener)
    return () => {
      this.stateListeners.delete(listener)
    }
  }

  isActive(): boolean {
    return this.active
  }

  isDisposed(): boolean {
    return this.disposed
  }

  getLastOffset(): number {
    return this.lastOffset
  }

  updateCallbacks(
    callbacks: Pick<
      TerminalSessionOptions,
      'realtime' | 'onInput' | 'onResize' | 'onDiagnostic' | 'isProcessActive' | 'onSnapshotTerminal'
    >,
  ): void {
    if (this.disposed) {
      return
    }

    const realtimeChanged = this.realtime !== callbacks.realtime
    this.realtime = callbacks.realtime
    this.onInput = callbacks.onInput
    this.onResize = callbacks.onResize
    this.onDiagnostic = callbacks.onDiagnostic
    this.isProcessActive = callbacks.isProcessActive
    this.onSnapshotTerminal = callbacks.onSnapshotTerminal

    if (realtimeChanged && this.active) {
      this.unsubscribeRealtime()
      this.subscribeRealtime()
    }
  }

  attach(container: HTMLElement): void {
    if (this.disposed) {
      return
    }

    if (this.attachedContainer && this.attachedContainer !== container) {
      this.detach()
    }

    this.attachedContainer = container

    if (this.hostElement.parentElement !== container) {
      container.appendChild(this.hostElement)
    }

    if (!this.opened) {
      this.opened = true
      this.term.open(this.hostElement)
      this.initWebglRenderer()
      this.watchFonts()
    }

    if (typeof ResizeObserver !== 'undefined') {
      this.resizeObserver = new ResizeObserver(() => {
        this.transientFitRetries = 0
        this.scheduleFit()
      })
      this.resizeObserver.observe(container)
    }

    if (typeof window !== 'undefined') {
      window.addEventListener('resize', this.onWindowResize)
      window.addEventListener('focus', this.onWindowFocus)
      window.addEventListener('kanbanshift:dock-resize-end', this.onWindowResize)
    }

    this.transientFitRetries = 0
    this.scheduleFit()
  }

  detach(): void {
    if (typeof window !== 'undefined') {
      window.removeEventListener('resize', this.onWindowResize)
      window.removeEventListener('focus', this.onWindowFocus)
      window.removeEventListener('kanbanshift:dock-resize-end', this.onWindowResize)
    }

    this.resizeObserver?.disconnect()
    this.resizeObserver = null

    cancelScheduledAnimationFrame(this.fitHandle)
    this.fitHandle = null
    this.transientFitRetries = 0

    if (this.resizeTimer !== null) {
      clearTimeout(this.resizeTimer)
      this.resizeTimer = null
    }

    this.pendingResize = null

    if (this.hostElement.parentElement) {
      this.hostElement.parentElement.removeChild(this.hostElement)
    }

    this.attachedContainer = null
  }

  setActive(nextActive: boolean): void {
    if (this.disposed) {
      return
    }

    if (nextActive === this.active) {
      return
    }

    this.active = nextActive

    if (nextActive) {
      this.subscribeRealtime()
      const afterOffset = this.lastOffset > 0 ? this.lastOffset : undefined
      void this.hydrate(afterOffset, false)
      this.scheduleFit()
      return
    }

    // Flush any already-accepted chunks before unsubscribing so xterm state matches lastOffset on re-activate.
    this.flushQueuedOutputNow()
    this.hydrationToken += 1
    this.pendingHydrationChunks = []
    this.unsubscribeRealtime()
  }

  focus(): void {
    if (!this.disposed) {
      this.term.focus()
    }
  }

  clear(): void {
    if (!this.disposed && typeof this.term.clear === 'function') {
      this.term.clear()
      this.updateState({ isScrolledUp: false })
    }
  }

  scrollToBottom(): void {
    if (!this.disposed && typeof this.term.scrollToBottom === 'function') {
      this.term.scrollToBottom()
      this.updateState({ isScrolledUp: false })
    }
  }

  findNext(query: string, options?: ISearchOptions): boolean {
    if (this.disposed || !query) {
      return false
    }

    return this.searchAddon.findNext(query, options)
  }

  findPrevious(query: string, options?: ISearchOptions): boolean {
    if (this.disposed || !query) {
      return false
    }

    return this.searchAddon.findPrevious(query, options)
  }

  clearSearch(): void {
    if (!this.disposed && typeof this.searchAddon.clearDecorations === 'function') {
      this.searchAddon.clearDecorations()
    }
  }

  handleContextMenu(event: { preventDefault(): void }): void {
    if (this.disposed) {
      return
    }

    event.preventDefault()

    if (this.copySelection()) {
      return
    }

    if (!this.canSendInput()) {
      return
    }

    this.pasteFromClipboard(false)
  }

  scheduleFit(): void {
    if (this.disposed || !this.attachedContainer || this.fitHandle !== null) {
      return
    }

    this.fitHandle = scheduleAnimationFrame(() => {
      this.fitHandle = null
      this.runFit()
    })
  }

  /** Accepts an incoming output chunk (exposed for unit tests and SignalR delivery). */
  receiveOutputChunk(chunk: TerminalOutputChunk): void {
    if (this.disposed || !this.active) {
      return
    }

    if (!this.hydrated) {
      this.pendingHydrationChunks.push(chunk)
      return
    }

    this.processLiveChunk(chunk)
  }

  dispose(): void {
    if (this.disposed) {
      return
    }

    this.disposed = true
    this.active = false
    this.hydrationToken += 1
    this.unsubscribeRealtime()
    this.detach()

    cancelScheduledAnimationFrame(this.outputFlushHandle)
    this.outputFlushHandle = null
    this.queuedChunks = []
    this.queuedBytes = 0
    this.pendingHydrationChunks = []
    this.pendingInput = ''

    this.stopThemeObserver()
    this.unwatchFonts()
    this.scrollDisposable?.dispose()
    this.dataDisposable.dispose()

    this.disposeWebglAddon()

    try {
      this.unicode11Addon.dispose()
    } catch {
      // Ignore addon dispose failures during teardown.
    }

    try {
      this.searchAddon.dispose()
    } catch {
      // Ignore addon dispose failures during teardown.
    }

    try {
      this.webLinksAddon.dispose()
    } catch {
      // Ignore addon dispose failures during teardown.
    }

    try {
      this.fitAddon.dispose()
    } catch {
      // Ignore addon dispose failures during teardown.
    }

    this.term.dispose()
    this.stateListeners.clear()
  }

  private updateState(patch: Partial<TerminalSessionState>): void {
    const next: TerminalSessionState = {
      ...this.state,
      ...patch,
    }

    if (
      next.colorsLimited === this.state.colorsLimited &&
      next.rendererMode === this.state.rendererMode &&
      next.isScrolledUp === this.state.isScrolledUp &&
      next.snapshotError === this.state.snapshotError &&
      next.transcript === this.state.transcript &&
      next.diagnosticNote === this.state.diagnosticNote
    ) {
      return
    }

    this.state = Object.freeze(next)
    this.stateListeners.forEach((listener) => {
      listener()
    })
  }

  private initWebglRenderer(): void {
    if (this.disposed) {
      return
    }

    let addon: WebglAddon | null = null

    try {
      addon = new WebglAddon(true)
      this.term.loadAddon(addon)
      this.webglAddon = addon

      if (typeof addon.onContextLoss === 'function') {
        this.webglContextLossDisposable = addon.onContextLoss(() => {
          this.handleWebglContextLoss()
        })
      }

      this.updateState({
        rendererMode: 'webgl',
        colorsLimited: false,
      })
    } catch (err) {
      if (addon) {
        try {
          addon.dispose()
        } catch {
          // Ignore partial WebGL addon disposal failure.
        }
      }

      this.webglAddon = null
      this.webglContextLossDisposable?.dispose()
      this.webglContextLossDisposable = null

      if (this.webglRetries < 1) {
        this.webglRetries += 1
        this.initWebglRenderer()
        return
      }

      const reason = err instanceof Error ? err.message : 'WebGL unavailable'
      this.fallbackToDomRenderer(reason)
    }
  }

  private handleWebglContextLoss(): void {
    if (this.disposed) {
      return
    }

    this.disposeWebglAddon()

    if (this.webglRetries < 1) {
      this.webglRetries += 1
      this.initWebglRenderer()
      return
    }

    this.fallbackToDomRenderer('WebGL context lost')
  }

  private disposeWebglAddon(): void {
    this.webglContextLossDisposable?.dispose()
    this.webglContextLossDisposable = null

    if (this.webglAddon) {
      try {
        this.webglAddon.dispose()
      } catch {
        // Ignore disposal failures after context loss.
      }

      this.webglAddon = null
    }
  }

  private watchFonts(): void {
    if (this.fontsWatched || this.disposed || typeof document === 'undefined' || !document.fonts) {
      return
    }

    this.fontsWatched = true
    const fontSet = document.fonts

    if (typeof fontSet.addEventListener === 'function') {
      fontSet.addEventListener('loadingdone', this.onFontsLoaded)
    }

    if (typeof fontSet.load === 'function') {
      void Promise.allSettled([
        fontSet.load('400 13px "JetBrains Mono"', TERMINAL_FONT_PROBE_TEXT),
        fontSet.load('700 13px "JetBrains Mono"', TERMINAL_FONT_PROBE_TEXT),
      ]).then(() => {
        this.refreshTerminalFonts()
      })
    }

    if (fontSet.ready && typeof fontSet.ready.then === 'function') {
      void fontSet.ready.then(() => {
        this.refreshTerminalFonts()
      })
    }
  }

  private unwatchFonts(): void {
    if (!this.fontsWatched) {
      return
    }

    this.fontsWatched = false

    if (typeof document !== 'undefined' && document.fonts && typeof document.fonts.removeEventListener === 'function') {
      document.fonts.removeEventListener('loadingdone', this.onFontsLoaded)
    }
  }

  private refreshTerminalFonts(): void {
    if (this.disposed || !this.opened) {
      return
    }

    this.term.options.fontFamily = readTerminalFontFamily()

    const addonWithAtlas = this.webglAddon as (WebglAddon & { clearTextureAtlas?: () => void }) | null
    const termWithAtlas = this.term as Terminal & { clearTextureAtlas?: () => void }

    if (addonWithAtlas && typeof addonWithAtlas.clearTextureAtlas === 'function') {
      try {
        addonWithAtlas.clearTextureAtlas()
      } catch {
        // Ignore if WebGL context is not active.
      }
    } else if (typeof termWithAtlas.clearTextureAtlas === 'function') {
      try {
        termWithAtlas.clearTextureAtlas()
      } catch {
        // Ignore if active renderer does not support clearing the texture atlas.
      }
    }

    if (typeof this.term.refresh === 'function' && this.term.rows > 0) {
      try {
        this.term.refresh(0, this.term.rows - 1)
      } catch {
        // Ignore refresh failures on mocked or closing terminals.
      }
    }

    this.transientFitRetries = 0
    this.scheduleFit()
  }

  private fallbackToDomRenderer(reason: string): void {
    const note = `Terminal ${this.terminalId}: WebGL renderer fell back to DOM (${reason}). Colors are limited.`
    recordDiagnostic(note, this.onDiagnostic)
    this.updateState({
      rendererMode: 'dom',
      colorsLimited: true,
      diagnosticNote: note,
    })
  }

  private subscribeRealtime(): void {
    if (!this.realtime || this.disposed) {
      return
    }

    this.unsubscribeOutput = this.realtime.subscribeTerminal(this.terminalId, (chunk) => {
      this.receiveOutputChunk(chunk)
    })
    this.offReconnected = this.realtime.onReconnected(() => {
      if (this.active && !this.disposed) {
        void this.hydrate(this.lastOffset, false)
      }
    })
  }

  private unsubscribeRealtime(): void {
    this.unsubscribeOutput?.()
    this.unsubscribeOutput = null
    this.offReconnected?.()
    this.offReconnected = null
  }

  private async hydrate(afterOffset: number | undefined, forceReset: boolean): Promise<void> {
    const token = ++this.hydrationToken
    this.hydrated = false

    try {
      const snapshot = await getTerminalSnapshot(this.terminalId, afterOffset, TERMINAL_TAIL_BYTES)

      if (this.disposed || !this.active || token !== this.hydrationToken) {
        return
      }

      this.updateState({ snapshotError: null, transcript: snapshot.transcript ?? null })

      if (snapshot.terminal) {
        this.onSnapshotTerminal?.(snapshot.terminal)
      }

      let scrollbackToWrite = snapshot.scrollback

      if (forceReset || (afterOffset !== undefined && snapshot.truncated)) {
        cancelScheduledAnimationFrame(this.outputFlushHandle)
        this.outputFlushHandle = null
        this.queuedChunks = []
        this.queuedBytes = 0
        this.palette.reset()
        this.term.reset()
        this.lastOffset = snapshot.endOffset
      } else {
        this.flushQueuedOutputNow()
        const prevLastOffset = this.lastOffset

        if (afterOffset !== undefined && snapshot.endOffset <= prevLastOffset) {
          scrollbackToWrite = ''
        } else if (afterOffset !== undefined && scrollbackToWrite.length > 0) {
          const sliceStartOffset = Math.max(
            snapshot.startOffset,
            snapshot.endOffset - utf8Encoder.encode(scrollbackToWrite).byteLength,
          )

          if (sliceStartOffset < prevLastOffset) {
            scrollbackToWrite = sliceUtf8Overlap(scrollbackToWrite, sliceStartOffset, prevLastOffset)
          }
        }

        this.lastOffset = Math.max(prevLastOffset, snapshot.endOffset)
      }

      if (snapshot.truncated && snapshot.modePrefix) {
        scrollbackToWrite = snapshot.modePrefix + scrollbackToWrite
      }

      if (scrollbackToWrite.length > 0) {
        this.writeOutput(scrollbackToWrite, () => {
          // Only the parsed buffer tells us whether the retained tail left the alternate screen.
          if (snapshot.truncated && token === this.hydrationToken && !this.disposed &&
            this.active && this.canSendInput() && this.term.buffer.active.type === 'alternate') {
            const { cols, rows } = this.term
            this.onResize?.(this.terminalId, cols <= 20 ? 21 : cols - 1, rows)
            this.onResize?.(this.terminalId, cols, rows)
          }
        })
      }

      this.hydrated = true

      const buffered = this.pendingHydrationChunks
      this.pendingHydrationChunks = []

      for (const next of buffered) {
        if (!this.hydrated || this.disposed || !this.active) {
          break
        }

        this.processLiveChunk(next)
      }

      this.updateScrollState()
    } catch {
      if (!this.disposed && this.active && token === this.hydrationToken) {
        this.updateState({ snapshotError: 'Could not load terminal scrollback.' })
        this.hydrated = true
      }
    }
  }

  private processLiveChunk(chunk: TerminalOutputChunk): void {
    if (this.disposed || chunk.endOffset <= this.lastOffset) {
      return
    }

    if (!this.canSendInput() && !this.statusResyncInFlight) {
      this.statusResyncInFlight = true
      void getTerminalSnapshot(this.terminalId, chunk.endOffset)
        .then((snap) => {
          if (!this.disposed && snap.terminal) {
            this.onSnapshotTerminal?.(snap.terminal)
          }
        })
        .catch(() => undefined)
        .finally(() => {
          this.statusResyncInFlight = false
        })
    }

    // Gap detected: immediately request snapshot starting from lastOffset.
    if (chunk.startOffset > this.lastOffset) {
      this.pendingHydrationChunks = [chunk]
      void this.hydrate(this.lastOffset, false)
      return
    }

    const payload =
      chunk.startOffset < this.lastOffset
        ? sliceUtf8Overlap(chunk.data, chunk.startOffset, this.lastOffset)
        : chunk.data

    const effectiveStart = Math.max(chunk.startOffset, this.lastOffset)
    const addedBytes = Math.max(payload.length, chunk.endOffset - effectiveStart)
    this.lastOffset = chunk.endOffset

    if (payload.length === 0) {
      return
    }

    this.queuedChunks.push(payload)
    this.queuedBytes += addedBytes

    // Backpressure: drop stale queue above 512 KB and fetch a fresh 512 KB tail snapshot without blocking the agent.
    if (this.queuedBytes > TERMINAL_QUEUE_HIGH_WATER_BYTES) {
      cancelScheduledAnimationFrame(this.outputFlushHandle)
      this.outputFlushHandle = null
      this.queuedChunks = []
      this.queuedBytes = 0
      this.pendingHydrationChunks = []
      void this.hydrate(undefined, true)
      return
    }

    if (this.outputFlushHandle === null) {
      this.outputFlushHandle = scheduleAnimationFrame(() => {
        this.outputFlushHandle = null
        this.flushQueuedOutputNow()
      })
    }
  }

  private flushQueuedOutputNow(): void {
    cancelScheduledAnimationFrame(this.outputFlushHandle)
    this.outputFlushHandle = null

    if (this.disposed || this.queuedChunks.length === 0) {
      this.queuedChunks = []
      this.queuedBytes = 0
      return
    }

    const combined = this.queuedChunks.length === 1 ? this.queuedChunks[0]! : this.queuedChunks.join('')
    this.queuedChunks = []
    this.queuedBytes = 0
    this.writeOutput(combined)
    this.updateScrollState()
  }

  private writeOutput(chunk: string, callback?: () => void): void {
    const output = this.state.colorsLimited ? this.palette.convert(chunk) : chunk
    if (output.length > 0) {
      this.term.write(output, callback)
    }
  }

  private isAncestorResizing(): boolean {
    const container = this.attachedContainer

    if (!container || typeof container.closest !== 'function') {
      return false
    }

    return container.closest('[data-dock-resizing="true"]') !== null
  }

  private readonly onWindowFocus = () => {
    if (this.active && this.canSendInput()) {
      // Another browser window may have resized the same PTY while this surface was unfocused.
      this.lastSize = { cols: 0, rows: 0 }
      this.scheduleFit()
    }
  }

  private runFit(): void {
    const container = this.attachedContainer

    if (this.disposed || !container) {
      return
    }

    if (container.clientWidth < MIN_TERMINAL_FIT_WIDTH || container.clientHeight < MIN_TERMINAL_FIT_HEIGHT) {
      if (this.transientFitRetries < MAX_TRANSIENT_FIT_RETRIES) {
        this.transientFitRetries += 1
        this.scheduleFit()
      }

      return
    }

    this.transientFitRetries = 0

    try {
      this.fitAddon.fit()
    } catch {
      return
    }

    // While the user is actively dragging the dock height handle, keep fitting visually on rAF
    // without sending intermediate ResizeTerminal RPCs; one final resize fires on drag end.
    if (this.isAncestorResizing()) {
      if (this.resizeTimer !== null) {
        clearTimeout(this.resizeTimer)
        this.resizeTimer = null
      }

      this.pendingResize = null
      return
    }

    const cols = this.term.cols
    const rows = this.term.rows

    if (cols > 0 && rows > 0 && (cols !== this.lastSize.cols || rows !== this.lastSize.rows)) {
      this.lastSize = { cols, rows }
      this.pendingResize = { cols, rows }

      if (this.resizeTimer !== null) {
        clearTimeout(this.resizeTimer)
      }

      this.resizeTimer = setTimeout(() => {
        this.resizeTimer = null

        if (this.disposed || !this.pendingResize) {
          return
        }

        const size = this.pendingResize
        this.pendingResize = null
        this.onResize?.(this.terminalId, size.cols, size.rows)
      }, TERMINAL_RESIZE_DEBOUNCE_MS)
    }
  }

  private canSendInput(): boolean {
    return this.isProcessActive ? this.isProcessActive() : true
  }

  private enqueueInput(data: string): void {
    if (this.disposed || data.length === 0 || !this.canSendInput()) {
      return
    }

    this.pendingInput += data

    if (this.inputFlushScheduled) {
      return
    }

    this.inputFlushScheduled = true
    queueMicrotask(() => {
      this.flushPendingInput()
    })
  }

  private flushPendingInput(): void {
    this.inputFlushScheduled = false

    if (this.disposed || this.pendingInput.length === 0) {
      this.pendingInput = ''
      return
    }

    const batch = this.pendingInput
    this.pendingInput = ''
    const chunks = splitInputIntoChunks(batch, TERMINAL_INPUT_CHUNK_BYTES)

    for (const chunk of chunks) {
      this.inputSendChain = this.inputSendChain.then(async () => {
        if (this.disposed) {
          return
        }

        if (this.onInput) {
          await this.onInput(this.terminalId, chunk)
          return
        }

        await sendTerminalInputChunk(this.realtime, this.terminalId, chunk)
      })
    }
  }

  private updateScrollState(): void {
    if (this.disposed) {
      return
    }

    const activeBuf = this.term.buffer?.active

    if (!activeBuf) {
      return
    }

    this.updateState({ isScrolledUp: activeBuf.viewportY < activeBuf.baseY })
  }

  private copySelection(): boolean {
    if (typeof this.term.hasSelection !== 'function' || !this.term.hasSelection()) {
      return false
    }

    const selectedText = typeof this.term.getSelection === 'function' ? this.term.getSelection() : ''

    if (!selectedText) {
      return false
    }

    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(selectedText).catch(() => undefined)
    }

    if (typeof this.term.clearSelection === 'function') {
      this.term.clearSelection()
    }

    return true
  }

  private pasteText(text: string): void {
    if (this.disposed || !text || !this.canSendInput()) {
      return
    }

    if (typeof this.term.paste === 'function') {
      this.term.paste(text)
      return
    }

    this.enqueueInput(text)
  }

  private pasteFromClipboard(fallbackCtrlVOnImage: boolean): void {
    if (typeof navigator === 'undefined' || !navigator.clipboard?.readText) {
      if (fallbackCtrlVOnImage && !this.disposed && this.canSendInput()) {
        this.enqueueInput('\x16')
      }

      return
    }

    void navigator.clipboard
      .readText()
      .then((text) => {
        if (this.disposed) {
          return
        }

        if (text && text.length > 0) {
          this.pasteText(text)
          return
        }

        if (fallbackCtrlVOnImage && this.canSendInput()) {
          // Empty text (e.g. image on clipboard): pass Ctrl+V (\x16) to the PTY so the CLI handles image paste.
          this.enqueueInput('\x16')
        }
      })
      .catch(() => {
        if (fallbackCtrlVOnImage && !this.disposed && this.canSendInput()) {
          this.enqueueInput('\x16')
        }
      })
  }

  private installKeyHandler(): void {
    if (typeof this.term.attachCustomKeyEventHandler !== 'function') {
      return
    }

    this.term.attachCustomKeyEventHandler((event: KeyboardEvent) => {
      const key = event.key.toLowerCase()

      // Let dock-level shortcuts pass through xterm without sending raw control/ESC sequences to the PTY (B26).
      if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && key === 'f') {
        return false
      }

      if (event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
        if (/^[1-9]$/.test(event.key) || /^Digit[1-9]$/.test(event.code)) {
          return false
        }

        if (event.key === '`' || event.code === 'Backquote') {
          return false
        }
      }

      if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && key === 'c') {
        event.preventDefault()

        if (event.type === 'keydown') {
          this.copySelection()
        }

        return false
      }

      if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && key === 'v') {
        event.preventDefault()

        if (event.type === 'keydown') {
          this.pasteFromClipboard(false)
        }

        return false
      }

      if (event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey && key === 'v') {
        event.preventDefault()

        if (event.type === 'keydown') {
          this.pasteFromClipboard(true)
        }

        return false
      }

      if (event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey && key === 'c') {
        if (typeof this.term.hasSelection === 'function' && this.term.hasSelection()) {
          event.preventDefault()

          if (event.type === 'keydown') {
            this.copySelection()
          }

          return false
        }

        // No text selected: let xterm forward SIGINT (\x03) directly to the PTY.
        return true
      }

      return true
    })
  }
}
