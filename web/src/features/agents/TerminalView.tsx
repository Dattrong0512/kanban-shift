import { TerminalSurface, type TerminalSurfaceActions, type TerminalSurfaceProps } from './TerminalSurface'

export type TerminalViewProps = TerminalSurfaceProps
export type { TerminalSurfaceActions }

/**
 * Lazy-loaded terminal surface entry point kept as a thin wrapper over `TerminalSurface`
 * so `@xterm/*` stays isolated from the main bundle and existing module consumers/mocks remain compatible.
 */
export function TerminalView(props: TerminalViewProps) {
  return <TerminalSurface {...props} />
}
