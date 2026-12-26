import type { DesktopUpdate, InstallResult } from './contract'
import type { StopResult } from './backend'

const RELEASES = 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v'

// The part of electron-updater that is used here.
export interface Updater {
  autoDownload: boolean
  autoInstallOnAppQuit: boolean
  checkForUpdates(): Promise<{ isUpdateAvailable: boolean; updateInfo: { version: string } } | null>
  downloadUpdate(): Promise<unknown>
  quitAndInstall(isSilent?: boolean, isForceRunAfter?: boolean): void
  on(event: 'download-progress', listener: (progress: { percent: number }) => void): unknown
  on(event: 'error', listener: (error: Error) => void): unknown
}

export interface UpdateHooks {
  // Stops the backend unless a workflow runs. The terminals go on.
  stopBackend(): Promise<StopResult>
  // The backend was stopped, but the update did not start.
  installFailed(): void
}

// Nothing is loaded or installed until the user asks for it.
export class Updates {
  private current: DesktopUpdate
  private readonly listeners = new Set<(update: DesktopUpdate) => void>()
  private checking: Promise<DesktopUpdate> | null = null
  private installing: Promise<InstallResult> | null = null
  private handedOver = false

  // Without an updater this app cannot replace itself, for example in development.
  constructor(
    private readonly updater: Updater | null,
    private readonly hooks: UpdateHooks
  ) {
    this.current = { state: updater ? 'none' : 'unsupported' }
    if (!updater) {
      return
    }

    updater.autoDownload = false
    updater.autoInstallOnAppQuit = false
    updater.on('download-progress', ({ percent }) => this.progress(percent))
    updater.on('error', () => this.lateError())
  }

  get update(): DesktopUpdate {
    return this.current
  }

  onChange(listener: (update: DesktopUpdate) => void): () => void {
    this.listeners.add(listener)
    return () => this.listeners.delete(listener)
  }

  check(): Promise<DesktopUpdate> {
    // A found update stays found: checking again would throw away what was loaded.
    if (!this.updater || this.installing || this.current.state === 'ready') {
      return Promise.resolve(this.current)
    }

    this.checking ??= this.look(this.updater).finally(() => {
      this.checking = null
    })
    return this.checking
  }

  // Loads the update when needed, then installs it when no workflow runs.
  install(): Promise<InstallResult> {
    if (!this.updater) {
      return Promise.resolve({ installing: false, busy: [] })
    }

    this.installing ??= this.loadAndInstall(this.updater).finally(() => {
      this.installing = null
    })
    return this.installing
  }

  private async look(updater: Updater): Promise<DesktopUpdate> {
    this.set({ state: 'checking' })
    try {
      const result = await updater.checkForUpdates()
      this.set(result?.isUpdateAvailable ? found('available', result.updateInfo.version) : { state: 'none' })
    } catch {
      this.set({ state: 'failed', message: 'KanbanShift could not check for an update. Check your internet connection and try again.' })
    }

    return this.current
  }

  private async loadAndInstall(updater: Updater): Promise<InstallResult> {
    await this.checking
    if (this.current.state === 'available' && !(await this.load(updater, this.current.version))) {
      return { installing: false, busy: [] }
    }

    if (this.current.state !== 'ready') {
      return { installing: false, busy: [] }
    }

    const stopped = await this.stopBackend()
    if (!stopped) {
      return { installing: false, busy: [] }
    }

    if (!stopped.stopped) {
      return { installing: false, busy: stopped.busy }
    }

    return { installing: this.handOver(updater), busy: [] }
  }

  private async load(updater: Updater, version: string): Promise<boolean> {
    this.set({ state: 'downloading', version, percent: 0 })
    try {
      await updater.downloadUpdate()
    } catch {
      this.set({ state: 'failed', message: 'KanbanShift could not load the update. Try again later.' })
      return false
    }

    this.set(found('ready', version))
    return true
  }

  private async stopBackend(): Promise<StopResult | null> {
    try {
      return await this.hooks.stopBackend()
    } catch {
      this.set({ state: 'failed', message: 'KanbanShift could not stop for the update. Try again.' })
      return null
    }
  }

  private handOver(updater: Updater): boolean {
    this.handedOver = true
    try {
      updater.quitAndInstall(true, true)
    } catch {
      this.lateError()
    }

    return this.handedOver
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
    this.set({ state: 'failed', message: 'KanbanShift could not install the update. Try again.' })
    this.hooks.installFailed()
  }

  private set(update: DesktopUpdate): void {
    this.current = update
    for (const listener of this.listeners) {
      listener(update)
    }
  }
}

// Reads what `codesign --display` says. macOS only replaces an app that a known developer signed.
export function hasDeveloper(description: string): boolean {
  return /^Authority=Developer ID Application:/m.test(description)
}

function found(state: 'available' | 'ready', version: string): DesktopUpdate {
  return { state, version, url: `${RELEASES}${encodeURIComponent(version)}` }
}
