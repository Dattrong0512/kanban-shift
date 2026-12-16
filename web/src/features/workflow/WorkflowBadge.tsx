import { AlertTriangle, CircleDot, Hand, Hourglass, Loader2, PauseCircle, type LucideIcon } from 'lucide-react'
import type { Substate } from '../../lib/workflow'

/** §17.3: status is icon + text, never colour alone. */
const MAP: Record<Substate, { icon: LucideIcon; label: string; tone: string; spin?: boolean }> = {
  idle: { icon: CircleDot, label: 'Idle', tone: 'text-muted-foreground' },
  running: { icon: Loader2, label: 'Running', tone: 'text-running', spin: true },
  awaitingUser: { icon: Hand, label: 'Needs you', tone: 'text-warning' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'text-danger' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'text-warning' },
}

const WAITING = { icon: Hourglass, label: 'Waiting', tone: 'text-muted-foreground', spin: false }

/** A running step that waits for a slot or its workspace (D17) shows Waiting, not Running. */
export function WorkflowBadge({ substate, waiting = false }: { substate: Substate; waiting?: boolean }) {
  const s = substate === 'running' && waiting ? WAITING : (MAP[substate] ?? MAP.idle)
  return (
    <span className={`inline-flex items-center gap-1 rounded-badge border border-border px-1.5 py-px text-[12px] ${s.tone}`}>
      <s.icon aria-hidden="true" className={`size-3.5 ${s.spin ? 'animate-spin motion-reduce:animate-none' : ''}`} />
      <span>{s.label}</span>
    </span>
  )
}
