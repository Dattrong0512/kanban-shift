import {
  CheckCircle2,
  Hand,
  Hourglass,
  Loader2,
  MessageSquare,
  RotateCcw,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import type { AgentSummary } from '../../lib/agents'
import { isTerminalActive, type TerminalDescriptor } from '../../lib/terminals'

export type TerminalTabActivityKind = 'working' | 'needs_you' | 'your_turn' | 'resumable' | 'failed' | 'waiting' | 'ended'

export interface TerminalTabStatusInfo {
  kind: TerminalTabActivityKind
  icon: LucideIcon
  tone: string
  spin: boolean
  label: string
}

function isSummaryForTerminal(terminal: TerminalDescriptor, summary: AgentSummary | null | undefined): summary is AgentSummary {
  if (!summary || summary.source === 'session') {
    return false
  }

  if (summary.terminalId && summary.terminalId !== terminal.terminalId) {
    return false
  }

  if (terminal.role === 'review' && summary.activeRole === 'code' && !summary.terminalId) {
    return false
  }

  return true
}

function isDescriptorResumable(terminal: TerminalDescriptor): boolean {
  if (terminal.resume) {
    return (
      terminal.resume.state === 'ready' ||
      terminal.resume.state === 'busy' ||
      terminal.resume.state === 'signed_out'
    )
  }

  if (terminal.status === 'interrupted') {
    return true
  }

  return Boolean(terminal.cliSessionId && terminal.cliSessionId.trim().length > 0)
}

/**
 * Activity-driven terminal tab status (B21).
 * Uses live AgentSummary activity rather than merely process liveness so an idle or question-waiting
 * terminal never shows a misleading spinning Working indicator.
 */
export function resolveTerminalTabStatus(
  terminal: TerminalDescriptor,
  summary?: AgentSummary | null,
): TerminalTabStatusInfo {
  if (terminal.status === 'failed' || (terminal.status === 'exited' && terminal.exitCode !== null && terminal.exitCode !== 0)) {
    return {
      kind: 'failed',
      icon: XCircle,
      tone: 'text-danger',
      spin: false,
      label: 'Failed',
    }
  }

  if (!isTerminalActive(terminal.status)) {
    if (isDescriptorResumable(terminal)) {
      return {
        kind: 'resumable',
        icon: RotateCcw,
        tone: 'text-warning',
        spin: false,
        label: 'Resumable',
      }
    }

    return {
      kind: 'ended',
      icon: CheckCircle2,
      tone: 'text-muted-foreground',
      spin: false,
      label: 'Ended',
    }
  }

  const matchedSummary = isSummaryForTerminal(terminal, summary) ? summary : null

  if (matchedSummary) {
    if (matchedSummary.needsUser || matchedSummary.status === 'needs_user') {
      return {
        kind: 'needs_you',
        icon: Hand,
        tone: 'text-warning',
        spin: false,
        label: 'Needs you',
      }
    }

    if (matchedSummary.status === 'failed') {
      return {
        kind: 'failed',
        icon: XCircle,
        tone: 'text-danger',
        spin: false,
        label: 'Failed',
      }
    }

    if (matchedSummary.status === 'running') {
      return {
        kind: 'working',
        icon: Loader2,
        tone: 'text-running',
        spin: true,
        label: 'Working',
      }
    }

    if (matchedSummary.status === 'interrupted') {
      return {
        kind: 'resumable',
        icon: RotateCcw,
        tone: 'text-warning',
        spin: false,
        label: 'Resumable',
      }
    }

    // Active process whose agent summary reports completed, waiting, paused_terminal, or cancelled: waiting for user turn.
    return {
      kind: 'your_turn',
      icon: MessageSquare,
      tone: 'text-success',
      spin: false,
      label: 'Your turn',
    }
  }

  if (terminal.status === 'queued') {
    return {
      kind: 'waiting',
      icon: Hourglass,
      tone: 'text-warning',
      spin: false,
      label: 'Waiting',
    }
  }

  return {
    kind: 'your_turn',
    icon: MessageSquare,
    tone: 'text-success',
    spin: false,
    label: 'Your turn',
  }
}

/**
 * Returns true when an active terminal's agent is currently executing work (so changing model/effort
 * should ask a brief confirmation first).
 */
export function isAgentCurrentlyWorking(
  terminal: TerminalDescriptor,
  summary?: AgentSummary | null,
): boolean {
  if (!isTerminalActive(terminal.status)) {
    return false
  }

  const status = resolveTerminalTabStatus(terminal, summary)
  return status.kind === 'working'
}
