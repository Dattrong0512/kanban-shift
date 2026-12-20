import {
  DEFAULT_TERMINAL_SESSION_STATE,
  TerminalSession,
  type TerminalSessionOptions,
  type TerminalSessionState,
} from './terminalSession'
import { registerTerminalPoolDisposer } from './terminalPoolRegistry'

export const MAX_LIVE_TERMINALS = 3

/**
 * LRU pool capping the number of live mounted xterm.js TerminalSession instances (max 3).
 * Evicted tabs are disposed cleanly and re-fetch their scrollback snapshot on reopen.
 */
export class TerminalPool {
  private readonly maxSize: number
  private readonly sessions = new Map<string, TerminalSession>()
  private readonly sessionUnsubscribes = new Map<string, () => void>()
  private readonly stateListeners = new Map<string, Set<() => void>>()

  constructor(maxSize = MAX_LIVE_TERMINALS) {
    this.maxSize = Math.max(1, maxSize)
  }

  size(): number {
    return this.sessions.size
  }

  ids(): string[] {
    return Array.from(this.sessions.keys())
  }

  get(terminalId: string): TerminalSession | undefined {
    const existing = this.sessions.get(terminalId)

    if (existing && existing.isDisposed()) {
      this.cleanupEntry(terminalId)
      return undefined
    }

    return existing
  }

  getSessionState(terminalId: string): TerminalSessionState {
    return this.get(terminalId)?.getState() ?? DEFAULT_TERMINAL_SESSION_STATE
  }

  subscribeSessionState(terminalId: string, listener: () => void): () => void {
    let listeners = this.stateListeners.get(terminalId)

    if (!listeners) {
      listeners = new Set<() => void>()
      this.stateListeners.set(terminalId, listeners)
    }

    listeners.add(listener)

    return () => {
      const current = this.stateListeners.get(terminalId)

      if (current) {
        current.delete(listener)

        if (current.size === 0) {
          this.stateListeners.delete(terminalId)
        }
      }
    }
  }

  acquire(options: TerminalSessionOptions): TerminalSession {
    const existing = this.get(options.terminalId)

    if (existing) {
      this.touch(options.terminalId)
      existing.updateCallbacks(options)
      return existing
    }

    const session = new TerminalSession(options)
    this.sessions.set(options.terminalId, session)
    const unsubscribe = session.subscribeState(() => {
      this.notifyStateListeners(options.terminalId)
    })
    this.sessionUnsubscribes.set(options.terminalId, unsubscribe)

    this.evictOverflow(options.terminalId)
    this.notifyStateListeners(options.terminalId)
    return session
  }

  touch(terminalId: string): void {
    const existing = this.sessions.get(terminalId)

    if (!existing) {
      return
    }

    this.sessions.delete(terminalId)
    this.sessions.set(terminalId, existing)
  }

  dispose(terminalId: string): void {
    const existing = this.sessions.get(terminalId)

    if (!existing) {
      return
    }

    this.cleanupEntry(terminalId)
    existing.dispose()
    this.notifyStateListeners(terminalId)
  }

  pruneExcept(validIds: ReadonlySet<string>): void {
    for (const id of Array.from(this.sessions.keys())) {
      if (!validIds.has(id)) {
        this.dispose(id)
      }
    }
  }

  disposeAll(): void {
    const entries = Array.from(this.sessions.entries())
    this.sessions.clear()

    for (const unsubscribe of this.sessionUnsubscribes.values()) {
      unsubscribe()
    }

    this.sessionUnsubscribes.clear()

    for (const [id, session] of entries) {
      session.dispose()
      this.notifyStateListeners(id)
    }
  }

  private evictOverflow(protectedId: string): void {
    while (this.sessions.size > this.maxSize) {
      let victimId: string | null = null

      for (const [id, session] of this.sessions.entries()) {
        if (id === protectedId) {
          continue
        }

        if (!session.isActive()) {
          victimId = id
          break
        }
      }

      if (victimId === null) {
        for (const id of this.sessions.keys()) {
          if (id !== protectedId) {
            victimId = id
            break
          }
        }
      }

      if (victimId === null) {
        break
      }

      this.dispose(victimId)
    }
  }

  private cleanupEntry(terminalId: string): void {
    this.sessions.delete(terminalId)
    const unsubscribe = this.sessionUnsubscribes.get(terminalId)

    if (unsubscribe) {
      unsubscribe()
      this.sessionUnsubscribes.delete(terminalId)
    }
  }

  private notifyStateListeners(terminalId: string): void {
    const listeners = this.stateListeners.get(terminalId)

    if (!listeners) {
      return
    }

    listeners.forEach((listener) => {
      listener()
    })
  }
}

export const defaultTerminalPool = new TerminalPool(MAX_LIVE_TERMINALS)

registerTerminalPoolDisposer((terminalId) => {
  defaultTerminalPool.dispose(terminalId)
})
