import { AlertTriangle, CheckCircle2, LogIn, Plus, RotateCcw, X, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import type { ProviderKind, ProviderStatus } from '../../lib/providers'
import type { Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../../lib/terminals'
import { useEffectiveResumeState } from './TerminalInfoStrip'

export interface SessionEndedBarProps {
  terminal: TerminalDescriptor
  realtime?: Realtime | null
  providerStatus?: ProviderStatus | null
  onResume: (terminal: TerminalDescriptor) => void
  onSignIn?: (provider: ProviderKind) => Promise<void> | void
  onNewSession: (terminal: TerminalDescriptor) => void
  onClose: (terminalId: string) => void
  onGoToOpenTerminal?: (activeTerminalId: string) => void
}

/**
 * Bottom bar rendered when the active terminal has ended or been interrupted (Section 3.1).
 * Keeps terminal scrollback readable while presenting `Session ended · Resume session · New session · Close`.
 */
export function SessionEndedBar({
  terminal,
  realtime = null,
  providerStatus = null,
  onResume,
  onSignIn,
  onNewSession,
  onClose,
  onGoToOpenTerminal,
}: SessionEndedBarProps) {
  const effectiveResumeState = useEffectiveResumeState(terminal, providerStatus, realtime)
  const resumeReason = terminal.resume?.reason ?? null
  const activeConflictId = terminal.resume?.activeTerminalId ?? null

  const isBlocked =
    effectiveResumeState === 'transcript_missing' ||
    effectiveResumeState === 'workspace_missing' ||
    effectiveResumeState === 'unsupported'
  const isSignedOut = effectiveResumeState === 'signed_out'
  const isBusy = effectiveResumeState === 'busy'
  const canResume =
    effectiveResumeState === 'ready' ||
    (effectiveResumeState === null && Boolean(terminal.cliSessionId))

  const statusTone =
    terminal.status === 'failed' || (terminal.status === 'exited' && terminal.exitCode !== null && terminal.exitCode !== 0)
      ? 'text-danger'
      : terminal.status === 'interrupted'
        ? 'text-warning'
        : 'text-muted-foreground'

  const StatusIcon =
    terminal.status === 'failed' || (terminal.status === 'exited' && terminal.exitCode !== null && terminal.exitCode !== 0)
      ? XCircle
      : terminal.status === 'interrupted'
        ? RotateCcw
        : CheckCircle2

  const detailText =
    terminal.status === 'interrupted'
      ? 'Interrupted'
      : terminal.status === 'failed' && terminal.errorDetail
        ? terminal.errorDetail
        : terminal.status === 'exited' && terminal.exitCode !== null && terminal.exitCode !== 0
          ? `Exit code ${terminal.exitCode}`
          : null

  return (
    <div
      role="status"
      aria-label={`Session ended for ${terminal.ticketKey}`}
      onClick={(e) => e.stopPropagation()}
      className="flex shrink-0 flex-wrap items-center gap-2 border-t border-border bg-surface px-3 py-1.5 text-[12px]"
    >
      <span className={`inline-flex items-center gap-1.5 font-medium ${statusTone}`}>
        <StatusIcon aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="text-foreground">Session ended</span>
        {detailText && <span className="font-normal text-muted-foreground">· {detailText}</span>}
      </span>

      <span aria-hidden="true" className="text-muted-foreground">
        ·
      </span>

      {isSignedOut && onSignIn ? (
        <Button
          variant="secondary"
          onClick={() => void onSignIn(terminal.provider)}
          className="h-7 px-2.5 text-[12px]"
        >
          <LogIn aria-hidden="true" className="size-3.5" />
          <span>Sign in</span>
        </Button>
      ) : isBusy && activeConflictId && onGoToOpenTerminal ? (
        <Button
          variant="secondary"
          onClick={() => onGoToOpenTerminal(activeConflictId)}
          className="h-7 px-2.5 text-[12px]"
        >
          <RotateCcw aria-hidden="true" className="size-3.5" />
          <span>Go to open terminal</span>
        </Button>
      ) : (
        <Button
          variant="primary"
          disabled={isBlocked || (!canResume && !isBusy)}
          title={isBlocked && resumeReason ? resumeReason : undefined}
          onClick={() => onResume(terminal)}
          className="h-7 px-2.5 text-[12px]"
        >
          <RotateCcw aria-hidden="true" className="size-3.5" />
          <span>Resume session</span>
        </Button>
      )}

      {isBlocked && resumeReason && (
        <span className="inline-flex items-center gap-1 text-[12px] text-muted-foreground">
          <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
          <span>{resumeReason}</span>
        </span>
      )}

      <Button
        variant="secondary"
        onClick={() => onNewSession(terminal)}
        className="h-7 px-2.5 text-[12px]"
      >
        <Plus aria-hidden="true" className="size-3.5" />
        <span>New session</span>
      </Button>

      <Button
        variant="ghost"
        onClick={() => onClose(terminal.terminalId)}
        className="ml-auto h-7 px-2.5 text-[12px]"
      >
        <X aria-hidden="true" className="size-3.5" />
        <span>Close</span>
      </Button>
    </div>
  )
}
