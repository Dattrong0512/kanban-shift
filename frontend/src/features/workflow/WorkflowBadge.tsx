import { AlertTriangle, CheckCircle2, CircleDot, Hand, Hourglass, Loader2, PauseCircle, type LucideIcon } from 'lucide-react'
import type { ChipTone } from '../../shared/ui/Chip'
import { columnLabel, notVerified, type Column, type Substate } from './workflowApi'

export interface StatusMeta {
  icon: LucideIcon
  label: string
  tone: ChipTone
  spin?: boolean
}

/** UI guidelines / D3: status is always icon + text; icon carries status colour, text stays ink. */
const SUBSTATE_MAP: Record<Substate, StatusMeta> = {
  idle: { icon: CircleDot, label: 'Idle', tone: 'neutral' },
  running: { icon: Loader2, label: 'Running', tone: 'running', spin: true },
  awaitingUser: { icon: Hand, label: 'Needs you', tone: 'warning' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'danger' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'warning' },
}

const WAITING: StatusMeta = { icon: Hourglass, label: 'Waiting', tone: 'neutral', spin: false }

/** Single status chip metadata for the sticky Ticket Panel header (shown once per ticket). */
export function ticketStatusMeta(column: Column, substate: Substate, waiting = false, skipped?: readonly Column[]): StatusMeta {
  if (substate === 'running' && waiting) {
    return WAITING
  }

  if (substate === 'idle') {
    if (column === 'done') {
      return notVerified(skipped)
        ? { icon: AlertTriangle, label: 'Done · Not verified', tone: 'warning' }
        : { icon: CheckCircle2, label: 'Done', tone: 'success' }
    }

    if (column === 'backlog') {
      return { icon: CircleDot, label: 'Backlog', tone: 'neutral' }
    }

    return { icon: CircleDot, label: columnLabel(column), tone: 'neutral' }
  }

  return SUBSTATE_MAP[substate] ?? SUBSTATE_MAP.idle
}
