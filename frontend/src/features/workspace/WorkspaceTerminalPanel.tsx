import { lazy, memo, Suspense, useCallback, useMemo, useState } from 'react'
import { Bot, Maximize2, Minimize2, Plus, Terminal, X } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { openProviderLogin, type ProviderKind } from '../providers/providerApi'
import {
  isTerminalActive,
  terminalRoleLabel,
  type TerminalDescriptor,
} from '../agents/terminalApi'
import { disposePooledTerminal } from '../agents/terminalPoolRegistry'
import {
  dismissProjectTerminal,
  focusProjectTab,
  handBackProjectTerminal,
  resizeProjectTerminal,
  restartProjectTerminal,
  sendProjectTerminalInput,
  startFreshProjectTerminal,
  stopProjectTerminal,
  useActiveTerminalTab,
  useTicketTerminals,
} from '../agents/useProjectTerminals'

const LazyTerminalTabPanel = lazy(() =>
  import('../agents/TerminalTabPanel').then((m) => ({ default: m.TerminalTabPanel })),
)

export interface WorkspaceTerminalPanelProps {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  promoted?: boolean
  canLaunchShell: boolean
  launchingShell?: boolean
  launchError?: string | null
  onLaunchShell: () => void
  onOpenAgentCli: () => void
  onPromote?: () => void
  onDemote?: () => void
}

function terminalShortLabel(terminal: TerminalDescriptor, shellIndex: number): string {
  if (terminal.kind === 'shell' || terminal.role === 'shell') {
    return shellIndex > 1 ? `Shell ${shellIndex}` : 'Shell'
  }

  return terminalRoleLabel(terminal)
}

/**
 * Strictly per-ticket terminal surface rendered either inside the Right Sidebar `Terminal` accordion
 * or promoted into Center-Right (Zone 3) via `⤢`.
 * Enforces ZERO `Activity` tab, ZERO `Logs` tab, and ZERO leakage from any other ticket.
 */
export const WorkspaceTerminalPanel = memo(function WorkspaceTerminalPanel({
  projectId,
  ticketId,
  realtime,
  promoted = false,
  canLaunchShell,
  launchingShell = false,
  launchError = null,
  onLaunchShell,
  onOpenAgentCli,
  onPromote,
  onDemote,
}: WorkspaceTerminalPanelProps) {
  const terminals = useTicketTerminals(projectId, ticketId)
  const projectActiveTab = useActiveTerminalTab(projectId)
  const [focusRequest, setFocusRequest] = useState(0)

  const activeTerminal = useMemo(() => {
    if (terminals.length === 0) {
      return null
    }

    const focusedMatch = terminals.find((t) => t.terminalId === projectActiveTab)

    if (focusedMatch) {
      return focusedMatch
    }

    return terminals.findLast((t) => isTerminalActive(t.status)) ?? terminals[terminals.length - 1] ?? null
  }, [terminals, projectActiveTab])

  const handleInput = useCallback(
    (terminalId: string, data: string) => {
      sendProjectTerminalInput(realtime, terminalId, data)
    },
    [realtime],
  )

  const handleResize = useCallback(
    (terminalId: string, cols: number, rows: number) => {
      resizeProjectTerminal(realtime, terminalId, cols, rows)
    },
    [realtime],
  )

  const handleCloseTerminal = useCallback(
    (terminalId: string) => {
      disposePooledTerminal(terminalId)
      dismissProjectTerminal(projectId, terminalId)
    },
    [projectId],
  )

  const handleStopTerminal = useCallback(
    (terminalId: string) => {
      void stopProjectTerminal(projectId, terminalId).catch(() => undefined)
    },
    [projectId],
  )

  const handleHandBack = useCallback(
    (terminalId: string) => {
      void handBackProjectTerminal(projectId, terminalId).catch(() => undefined)
    },
    [projectId],
  )

  const handleRestartTerminal = useCallback(
    (terminal: TerminalDescriptor) => {
      void restartProjectTerminal(projectId, terminal).catch(() => undefined)
    },
    [projectId],
  )

  const handleSwitchModelEffort = useCallback(
    async (terminal: TerminalDescriptor, next: { model: string; effort: string }) => {
      await restartProjectTerminal(projectId, terminal, next)
    },
    [projectId],
  )

  const handleNewSession = useCallback(
    (terminal: TerminalDescriptor) => {
      if (terminal.kind === 'shell' || terminal.role === 'shell') {
        onLaunchShell()
        return
      }

      if (!isTerminalActive(terminal.status)) {
        onOpenAgentCli()
        return
      }

      void startFreshProjectTerminal(projectId, terminal).catch(() => undefined)
    },
    [projectId, onLaunchShell, onOpenAgentCli],
  )

  const handleSignIn = useCallback(async (provider: ProviderKind) => {
    await openProviderLogin(provider)
  }, [])

  const handleFocusTerminal = useCallback(
    (terminalId: string) => {
      focusProjectTab(projectId, terminalId)
      setFocusRequest((n) => n + 1)
    },
    [projectId],
  )

  const shellCounters = useMemo(() => {
    const map = new Map<string, number>()
    let count = 0

    for (const term of terminals) {
      if (term.kind === 'shell' || term.role === 'shell') {
        count += 1
        map.set(term.terminalId, count)
      }
    }

    return map
  }, [terminals])

  return (
    <section
      aria-label="Workspace terminal"
      data-testid={promoted ? 'promoted-workspace-terminal' : 'sidebar-workspace-terminal'}
      className={
        promoted
          ? 'flex h-full w-full min-h-0 min-w-0 flex-1 flex-col bg-surface'
          : 'flex h-[360px] min-h-[280px] w-full min-w-0 flex-col bg-surface'
      }
    >
      {/* Slim header/tab bar strictly scoped to THIS ticket's terminals */}
      {(promoted || terminals.length > 0) && (
        <div className="flex h-8 shrink-0 items-center justify-between gap-1 border-b border-border bg-surface px-2">
          <div role="tablist" aria-label="Ticket terminals" className="flex min-w-0 flex-1 items-center gap-1 overflow-x-auto">
            {terminals.length === 0 ? (
              <span className="inline-flex items-center gap-1.5 px-1 text-[12px] font-medium text-muted-foreground">
                <Terminal aria-hidden="true" className="size-3.5 shrink-0" />
                <span>Terminal</span>
              </span>
            ) : (
              terminals.map((term) => {
                const selected = activeTerminal?.terminalId === term.terminalId
                const active = isTerminalActive(term.status)
                const label = terminalShortLabel(term, shellCounters.get(term.terminalId) ?? 1)
                return (
                  <div
                    key={term.terminalId}
                    className={`inline-flex h-6 shrink-0 items-center gap-1 rounded-md px-1.5 text-[12px] transition-colors duration-150 ${
                      selected
                        ? 'bg-card font-medium text-foreground ring-1 ring-inset ring-border'
                        : 'text-muted-foreground hover:bg-muted hover:text-foreground'
                    }`}
                  >
                    <button
                      type="button"
                      role="tab"
                      data-terminal-tab={term.terminalId}
                      aria-selected={selected}
                      aria-label={`${term.ticketKey} · ${label}`}
                      onClick={() => handleFocusTerminal(term.terminalId)}
                      className="inline-flex cursor-pointer items-center gap-1.5"
                    >
                      <span
                        aria-hidden="true"
                        className={`size-1.5 rounded-full ${active ? 'bg-success' : 'bg-subtle-foreground'}`}
                      />
                      <span className="whitespace-nowrap">{label}</span>
                    </button>
                    <button
                      type="button"
                      aria-label={`Close ${label}`}
                      title={`Close ${label}`}
                      onClick={() => handleCloseTerminal(term.terminalId)}
                      className="inline-flex size-4 cursor-pointer items-center justify-center rounded text-muted-foreground hover:bg-muted hover:text-foreground"
                    >
                      <X aria-hidden="true" className="size-2.5" />
                    </button>
                  </div>
                )
              })
            )}
          </div>

          {promoted ? (
            <div className="flex shrink-0 items-center gap-0.5">
              <button
                type="button"
                disabled={!canLaunchShell || launchingShell}
                onClick={onLaunchShell}
                aria-label="New workspace shell"
                title="New workspace shell"
                className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
              >
                <Plus aria-hidden="true" className="size-3.5" />
              </button>

              <button
                type="button"
                onClick={onOpenAgentCli}
                aria-label="Open in CLI"
                title="Open interactive agent CLI"
                className="inline-flex h-6 cursor-pointer items-center gap-1 rounded-md px-1.5 text-[12px] text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
              >
                <Bot aria-hidden="true" className="size-3.5" />
                <span className="hidden sm:inline">CLI</span>
              </button>

              {onDemote && (
                <button
                  type="button"
                  onClick={onDemote}
                  aria-label="Collapse terminal to sidebar"
                  title="Collapse terminal to sidebar"
                  className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
                >
                  <Minimize2 aria-hidden="true" className="size-3.5" />
                </button>
              )}
            </div>
          ) : (
            onPromote && (
              <button
                type="button"
                onClick={onPromote}
                aria-label="Open full terminal"
                title="Open full terminal"
                className="inline-flex h-6 shrink-0 cursor-pointer items-center gap-1 rounded-md px-1.5 text-[12px] font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
              >
                <Maximize2 aria-hidden="true" className="size-3" />
                <span>Full size</span>
              </button>
            )
          )}
        </div>
      )}

      {launchError && (
        <p role="alert" className="border-b border-border bg-danger/5 px-3 py-1.5 text-[12px] text-danger">
          {launchError}
        </p>
      )}

      {activeTerminal ? (
        <div className="flex min-h-0 min-w-0 w-full flex-1 flex-col">
          <Suspense
            fallback={
              <p role="status" className="m-auto text-[12.5px] text-muted-foreground">
                Loading terminal…
              </p>
            }
          >
            <LazyTerminalTabPanel
              projectId={projectId}
              terminal={activeTerminal}
              realtime={realtime}
              focusRequest={focusRequest}
              onInput={handleInput}
              onResize={handleResize}
              onSwitchModelEffort={handleSwitchModelEffort}
              onResumeTerminal={handleRestartTerminal}
              onNewSession={handleNewSession}
              onSignIn={handleSignIn}
              onHandBack={handleHandBack}
              onStop={handleStopTerminal}
              onClose={handleCloseTerminal}
              onFocusTerminal={handleFocusTerminal}
            />
          </Suspense>
        </div>
      ) : (
        <div className="flex min-h-0 flex-1 flex-col items-center justify-center gap-2 p-4 text-center">
          <Terminal aria-hidden="true" className="size-5 text-muted-foreground" />
          <p className="text-[12.5px] text-muted-foreground">
            {launchingShell
              ? 'Starting workspace shell…'
              : canLaunchShell
                ? 'Open a workspace shell or interactive agent CLI for this ticket.'
                : 'Start this ticket first to open a workspace shell.'}
          </p>
          {canLaunchShell && !launchingShell && (
            <div className="flex flex-wrap items-center justify-center gap-1.5">
              <button
                type="button"
                onClick={onLaunchShell}
                className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md border border-border bg-card px-2.5 text-[12px] font-medium text-foreground transition-colors duration-150 hover:bg-muted"
              >
                <Plus aria-hidden="true" className="size-3" />
                <span>New shell</span>
              </button>
              <button
                type="button"
                onClick={onOpenAgentCli}
                className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md border border-border bg-card px-2.5 text-[12px] font-medium text-foreground transition-colors duration-150 hover:bg-muted"
              >
                <Bot aria-hidden="true" className="size-3" />
                <span>Open in CLI</span>
              </button>
              {!promoted && onPromote && (
                <button
                  type="button"
                  onClick={onPromote}
                  className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md border border-border bg-card px-2.5 text-[12px] font-medium text-foreground transition-colors duration-150 hover:bg-muted"
                >
                  <Maximize2 aria-hidden="true" className="size-3" />
                  <span>Open full terminal</span>
                </button>
              )}
            </div>
          )}
        </div>
      )}
    </section>
  )
})
