import { lazy, Suspense, useEffect, useMemo, useState } from 'react'
import { AlertTriangle, ExternalLink, Info, Loader2, MessageSquare, Terminal } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { Button } from '../../shared/ui/Button'
import type { Session } from '../agents/sessionApi'
import {
  isTerminalActive,
  listProjectTerminals,
  resizeTerminal,
  sendTerminalInput,
  stopTerminal,
  terminalProviderLabel,
  type TerminalDescriptor,
} from '../agents/terminalApi'
import type { ProviderKind } from '../providers/providerApi'
import { supportsSharedTerminal } from './projectChatApi'

const LazyTerminalTabPanel = lazy(() =>
  import('../agents/TerminalTabPanel').then((module) => ({ default: module.TerminalTabPanel })),
)

export interface ProjectChatTerminalPaneProps {
  project: Project
  session: Session | null
  provider: ProviderKind
  realtime: Realtime | null
  onBackToChat: () => void
  onOpenExternalTerminal?: (context: { project: Project; session: Session | null }) => void
}

/**
 * Terminal view paired with ProjectChat (WS-01, D42, TERM-01, TERM-02).
 * Reuses the shared CLI terminal process when supported (Claude Code / Codex) and clearly marks
 * unsupported CLIs (Gemini CLI) as an independent terminal while keeping the chat running.
 */
export function ProjectChatTerminalPane({
  project,
  session,
  provider,
  realtime,
  onBackToChat,
  onOpenExternalTerminal,
}: ProjectChatTerminalPaneProps) {
  const requestKey = `${project.id}:${session?.id ?? ''}`
  const [terminalState, setTerminalState] = useState<{
    key: string
    terminals: TerminalDescriptor[]
    error: string | null
  }>({
    key: '',
    terminals: [],
    error: null,
  })
  const loading = terminalState.key !== requestKey
  const loadError = loading ? null : terminalState.error
  const effectiveProvider = session?.provider ?? provider
  const sharedSupported = supportsSharedTerminal(effectiveProvider)

  useEffect(() => {
    let cancelled = false

    listProjectTerminals(project.id, true)
      .then((list) => {
        if (!cancelled) {
          setTerminalState({ key: requestKey, terminals: list, error: null })
        }
      })
      .catch(() => {
        if (!cancelled) {
          setTerminalState({ key: requestKey, terminals: [], error: 'Could not load project terminals.' })
        }
      })

    return () => {
      cancelled = true
    }
  }, [project.id, requestKey])

  const sharedTerminal = useMemo(() => {
    if (loading || !session || !sharedSupported) {
      return null
    }

    return (
      terminalState.terminals.find((item) => item.kind === 'chat' && item.chatSessionId === session.id) ?? null
    )
  }, [loading, terminalState.terminals, session, sharedSupported])

  const handleInput = (terminalId: string, data: string) => {
    if (realtime?.isHubConnected()) {
      void realtime.sendTerminalInput(terminalId, data)
      return
    }

    void sendTerminalInput(terminalId, data).catch(() => undefined)
  }

  const handleResize = (terminalId: string, cols: number, rows: number) => {
    if (realtime?.isHubConnected()) {
      void realtime.resizeTerminal(terminalId, cols, rows)
      return
    }

    void resizeTerminal(terminalId, cols, rows).catch(() => undefined)
  }

  const handleStop = (terminalId: string) => {
    void stopTerminal(terminalId).catch(() => undefined)
  }

  return (
    <section
      aria-label="Project terminal"
      data-testid="project-chat-terminal"
      className="flex min-h-0 flex-1 flex-col bg-surface"
    >
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-shell-divider bg-card px-4 py-2">
        <div className="flex min-w-0 flex-wrap items-center gap-2 text-meta">
          <Terminal aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
          {session && sharedTerminal && sharedSupported ? (
            <span className="font-medium text-foreground">Shared session {session.id}</span>
          ) : session ? (
            <span className="font-medium text-foreground">Session {session.id}</span>
          ) : (
            <span className="font-medium text-foreground">Terminal</span>
          )}
          <span aria-hidden="true" className="text-muted-foreground">·</span>
          <span className="truncate font-mono text-code text-muted-foreground" title={project.repoPath}>
            {project.repoPath}
          </span>
        </div>

        <div className="flex shrink-0 items-center gap-2">
          {onOpenExternalTerminal && (
            <Button
              variant="secondary"
              onClick={() => onOpenExternalTerminal({ project, session })}
            >
              <ExternalLink aria-hidden="true" className="size-3.5" />
              Open terminal
            </Button>
          )}
          <Button variant="secondary" onClick={onBackToChat}>
            <MessageSquare aria-hidden="true" className="size-3.5" />
            Chat
          </Button>
        </div>
      </div>

      {!sharedSupported && (
        <div role="status" className="flex items-start gap-2 border-b border-shell-divider bg-tint-amber px-4 py-2.5 text-meta text-foreground">
          <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <div className="flex flex-col gap-0.5">
            <span className="font-semibold">Independent terminal</span>
            <span className="text-muted-foreground">
              {terminalProviderLabel(effectiveProvider)} does not share its terminal process with Chat. Your chat keeps running.
            </span>
          </div>
        </div>
      )}

      {loadError && (
        <div role="alert" className="flex items-center gap-2 border-b border-shell-divider bg-card px-4 py-2 text-meta text-danger">
          <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{loadError}</span>
        </div>
      )}

      {loading ? (
        <div className="flex flex-1 items-center justify-center gap-2 p-6 text-meta text-muted-foreground" role="status">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Checking terminal session…</span>
        </div>
      ) : sharedTerminal && realtime ? (
        <div className="flex min-h-0 flex-1 flex-col">
          <Suspense
            fallback={
              <p role="status" className="m-auto text-meta text-muted-foreground">
                Loading terminal…
              </p>
            }
          >
            <LazyTerminalTabPanel
              projectId={project.id}
              terminal={sharedTerminal}
              realtime={realtime}
              focusRequest={0}
              onInput={handleInput}
              onResize={handleResize}
              onNewSession={onBackToChat}
              onSignIn={async () => undefined}
              onStop={handleStop}
              onFocusTerminal={() => undefined}
            />
          </Suspense>
        </div>
      ) : (
        <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center">
          <Terminal aria-hidden="true" className="size-5 text-muted-foreground" />
          <p className="text-ui font-medium text-foreground">
            {sharedTerminal
              ? isTerminalActive(sharedTerminal.status)
                ? `Connected to live terminal ${sharedTerminal.terminalId}`
                : `Terminal ${sharedTerminal.terminalId} is ${sharedTerminal.status}`
              : 'No live terminal attached for this repository'}
          </p>
          <p className="max-w-[460px] break-all font-mono text-code text-muted-foreground">
            {project.repoPath}
          </p>
        </div>
      )}
    </section>
  )
}
