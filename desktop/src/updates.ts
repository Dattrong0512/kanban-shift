import type { DesktopUpdate, Language, UpdateMode } from './contract'
import type { StopResult } from './backend'
import { translate } from './text'

const RELEASES = 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v'
const FIRST_CHECK_MS = 10_000
const CHECK_EVERY_MS = 6 * 60 * 60 * 1000
const TRY_AGAIN_MS = 15_000

interface Found {
  version: string
  url: string
}

export interface ReleaseInfo {
  version: string
  // From electron-builder.yml of the new version.
  vendor?: { terminalProtocol?: unknown } | null
}

// The part of electron-updater that is used here.
export interface Updater {
  autoDownload: boolean
  autoInstallOnAppQuit: boolean
  checkForUpdates(): Promise<{ isUpdateAvailable: boolean; updateInfo: ReleaseInfo } | null>
  downloadUpdate(): Promise<unknown>
  quitAndInstall(isSilent?: boolean, isForceRunAfter?: boolean): void
  on(event: 'download-progress', listener: (progress: { percent: number }) => void): unknown
  on(event: 'error', listener: (error: Error) => void): unknown
}

export interface UpdateOptions {
  mode: UpdateMode
  saveMode(mode: UpdateMode): void
  // macOS does not let an app without a known developer replace itself. Then the user loads the new version from the release page.
  canInstall: boolean
  // Stops the backend unless that interrupts something. Terminals go on when the new version speaks the same protocol as they do.
  stopBackend(terminalProtocol: number | null): Promise<StopResult>
  // The backend was stopped, but the update did not start.
  startBackend(): void
}

// Check: tells about a new version. Install: also loads it, and installs it when the user quits. Off: looks only when asked.
// No mode interrupts work: "Update & Restart" waits until nothing runs that the restart would end.
export class Updates {
  private current: DesktopUpdate
  private currentMode: UpdateMode
  private terminalProtocol: number | null = null
  private readonly listeners = new Set<(update: DesktopUpdate) => void>()
  private checking: Promise<DesktopUpdate> | null = null
  private installing: Promise<DesktopUpdate> | null = null
  private timer: NodeJS.Timeout | undefined
  private retry: NodeJS.Timeout | undefined
  private canceled = false
  private handedOver = false

  // Without an updater this app is not an installed one.
  constructor(
    private readonly updater: Updater | null,
    private readonly options: UpdateOptions
  ) {
    this.current = { state: updater ? 'none' : 'unsupported' }
    this.currentMode = options.mode
    if (!updater) {
      return
    }

    updater.autoDownload = false
    updater.autoInstallOnAppQuit = this.installsOnQuit
    updater.on('download-progress', ({ percent }) => this.progress(percent))
    updater.on('error', () => this.lateError())
  }

  get update(): DesktopUpdate {
    return this.current
  }

  get mode(): UpdateMode {
    return this.currentMode
  }

  // Looks from time to time, as the mode says.
  start(): void {
    this.plan(FIRST_CHECK_MS)
  }

  stop(): void {
    clearTimeout(this.timer)
    clearTimeout(this.retry)
  }

  setMode(mode: UpdateMode): void {
    this.currentMode = mode
    this.options.saveMode(mode)
    if (this.updater) {
      this.updater.autoInstallOnAppQuit = this.installsOnQuit
    }

    this.plan(0)
  }

  onChange(listener: (update: DesktopUpdate) => void): () => void {
    this.listeners.add(listener)
    return () => this.listeners.delete(listener)
  }

  check(quiet = false): Promise<DesktopUpdate> {
    // Another check would throw away what was loaded.
    if (!this.updater || this.installing || this.current.state === 'ready' || this.current.state === 'waiting') {
      return Promise.resolve(this.current)
    }

    this.checking ??= this.look(this.updater, quiet).finally(() => {
      this.checking = null
    })
    return this.checking
  }

  // "Update & Restart": loads the update when needed and installs it as soon as nothing is in the way.
  install(): Promise<DesktopUpdate> {
    if (!this.updater || !this.options.canInstall) {
      return Promise.resolve(this.current)
    }

    clearTimeout(this.retry)
    this.canceled = false
    this.installing ??= this.loadAndInstall(this.updater).finally(() => {
      this.installing = null
    })
    return this.installing
  }

  // The user does not want to wait for the restart any more.
  cancel(): DesktopUpdate {
    clearTimeout(this.retry)
    this.canceled = true
    if (this.current.state === 'waiting') {
      this.set({ state: 'ready', ...this.found(this.current) })
    }

    return this.current
  }

  private get installsOnQuit(): boolean {
    return this.currentMode === 'install' && this.options.canInstall
  }

  private plan(afterMs: number): void {
    clearTimeout(this.timer)
    if (this.updater && this.currentMode !== 'off') {
      this.timer = setTimeout(() => void this.background().finally(() => this.plan(CHECK_EVERY_MS)), afterMs)
      this.timer.unref()
    }
  }

  private async background(): Promise<void> {
    const update = await this.check(true)
    if (update.state === 'available' && this.installsOnQuit && !this.installing) {
      await this.load(this.updater!, update, true)
    }
  }

  // The user did not ask for a quiet check, so nobody has to know that it failed.
  private async look(updater: Updater, quiet: boolean): Promise<DesktopUpdate> {
    const before = this.current
    if (!quiet) {
      this.set({ state: 'checking' })
    }

    try {
      const result = await updater.checkForUpdates()
      if (result?.isUpdateAvailable) {
        const { version, vendor } = result.updateInfo
        this.terminalProtocol = typeof vendor?.terminalProtocol === 'number' ? vendor.terminalProtocol : null
        this.set({ state: 'available', version, url: `${RELEASES}${encodeURIComponent(version)}`, manual: !this.options.canInstall })
      } else {
        this.set({ state: 'none' })
      }
    } catch {
      this.set(quiet ? before : failed('check'))
    }

    return this.current
  }

  private async loadAndInstall(updater: Updater): Promise<DesktopUpdate> {
    await this.checking
    if (this.current.state === 'available') {
      await this.load(updater, this.current, false)
    }

    if (!this.canceled && (this.current.state === 'ready' || this.current.state === 'waiting')) {
      await this.stopAndInstall(updater, this.found(this.current))
    }

    return this.current
  }

  private async load(updater: Updater, update: Found, quiet: boolean): Promise<void> {
    const found = this.found(update)
    this.set({ state: 'downloading', ...found, percent: 0 })
    try {
      await updater.downloadUpdate()
      this.set({ state: 'ready', ...found })
    } catch {
      this.set(quiet ? { state: 'available', ...found, manual: false } : failed('download'))
    }
  }

  private async stopAndInstall(updater: Updater, found: Found): Promise<void> {
    let result: StopResult
    try {
      result = await this.options.stopBackend(this.terminalProtocol)
    } catch {
      this.set(failed('stop'))
      return
    }

    if (this.canceled) {
      this.set({ state: 'ready', ...found })
      if (result.stopped) {
        this.options.startBackend()
      }

      return
    }

    if (!result.stopped) {
      this.set({ state: 'waiting', ...found, busy: result.busy })
      this.retry = setTimeout(() => void this.install(), TRY_AGAIN_MS)
      this.retry.unref()
      return
    }

    this.handedOver = true
    this.set({ state: 'installing', ...found })
    try {
      updater.quitAndInstall(true, true)
    } catch {
      this.lateError()
    }
  }

  private progress(percent: number): void {
    if (this.current.state === 'downloading') {
      this.set({ ...this.current, percent: Math.min(100, Math.max(0, Math.round(percent))) })
    }
  }

  // Errors of a check or a download also come as a rejected promise. This one is for the installer, which has no promise.
  private lateError(): void {
    if (!this.handedOver) {
      return
    }

    this.handedOver = false
    this.set(failed('install'))
    this.options.startBackend()
  }

  private found({ version, url }: Found): Found {
    return { version, url }
  }

  private set(update: DesktopUpdate): void {
    this.current = update
    for (const listener of this.listeners) {
      listener(update)
    }
  }
}

type Failed = Extract<DesktopUpdate, { state: 'failed' }>

function failed(reason: Failed['reason'], language: Language = 'en'): Failed {
  return { state: 'failed', reason, message: translate(language, `update.failed.${reason}`) }
}

// Only a failure has a text of this app.
export function localizeUpdate(update: DesktopUpdate, language: Language): DesktopUpdate {
  return update.state === 'failed' ? failed(update.reason, language) : update
}

// Reads what `codesign --display` says. macOS only replaces an app that a known developer signed.
export function hasDeveloper(description: string): boolean {
  return /^Authority=Developer ID Application:/m.test(description)
}
