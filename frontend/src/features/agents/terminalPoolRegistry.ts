/**
 * Lightweight indirection so AgentDock can dispose pooled terminal sessions synchronously
 * without statically importing `@xterm/*` into the initial entry bundle.
 */
let poolDisposer: ((terminalId: string) => void) | null = null

export function registerTerminalPoolDisposer(disposer: (terminalId: string) => void): void {
  poolDisposer = disposer
}

export function disposePooledTerminal(terminalId: string): void {
  poolDisposer?.(terminalId)
}
