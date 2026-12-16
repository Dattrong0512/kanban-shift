import { AlertTriangle, CheckCircle2, CircleDot, Hand, Hourglass, Loader2, PauseCircle, type LucideIcon } from 'lucide-react'
import { Chip, type ChipTone } from '../../components/Chip'
import { columnLabel, type Column, type Substate } from '../../lib/workflow'

export interface StatusMeta {
  icon: LucideIcon
  label: string
  tone: ChipTone
  spin?: boolean
}

/** §17.3 / D3: status is always icon + text; icon carries status colour, text stays ink. */
const SUBSTATE_MAP: Record<Substate, StatusMeta> = {
  idle: { icon: CircleDot, label: 'Idle', tone: 'neutral' },
  running: { icon: Loader2, label: 'Running', tone: 'running', spin: true },
  awaitingUser: { icon: Hand, label: 'Needs you', tone: 'warning' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'danger' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'warning' },
}

const WAITING: StatusMeta = { icon: Hourglass, label: 'Waiting', tone: 'neutral', spin: false }

/** Single status chip metadata for the sticky Ticket Panel header (shown once per ticket). */
export function ticketStatusMeta(column: Column, substate: Substate, waiting = false): StatusMeta {
  if (substate === 'running' && waiting) {
    return WAITING
  }

  if (substate === 'idle') {
    if (column === 'done') {
      return { icon: CheckCircle2, label: 'Done', tone: 'success' }
    }

    if (column === 'backlog') {
      return { icon: CircleDot, label: 'Backlog', tone: 'neutral' }
    }

    return { icon: CircleDot, label: columnLabel(column), tone: 'neutral' }
  }

  return SUBSTATE_MAP[substate] ?? SUBSTATE_MAP.idle
}

/** A running step that waits for a slot or its workspace (D17) shows Waiting, not Running. */
export function WorkflowBadge({ substate, waiting = false }: { substate: Substate; waiting?: boolean }) {
  const s = substate === 'running' && waiting ? WAITING : (SUBSTATE_MAP[substate] ?? SUBSTATE_MAP.idle)
  return (
    <Chip tone={s.tone} icon={s.icon} spin={s.spin}>
      {s.label}
    </Chip>
  )
}
