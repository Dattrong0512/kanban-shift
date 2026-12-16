import { AlertTriangle, CheckCircle2, Clock, Hand, Loader2, PauseCircle, XCircle, type LucideIcon } from 'lucide-react'
import { Chip, type ChipTone } from './Chip'

/** §17.3: status is always icon + text, never colour alone (D3). */
export type Status = 'running' | 'passed' | 'approved' | 'failed' | 'rejected' | 'blocked' | 'awaiting' | 'queued' | 'interrupted'

const MAP: Record<Status, { icon: LucideIcon; label: string; tone: ChipTone; spin?: boolean }> = {
  running: { icon: Loader2, label: 'Running', tone: 'running', spin: true },
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'success' },
  approved: { icon: CheckCircle2, label: 'Approved', tone: 'success' },
  failed: { icon: XCircle, label: 'Failed', tone: 'danger' },
  rejected: { icon: XCircle, label: 'Rejected', tone: 'danger' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'warning' },
  awaiting: { icon: Hand, label: 'Awaiting', tone: 'warning' },
  queued: { icon: Clock, label: 'Queued', tone: 'neutral' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'neutral' },
}

export function StatusBadge({ status, label }: { status: Status; label?: string }) {
  const { icon, label: text, tone, spin } = MAP[status]
  return (
    <Chip tone={tone} icon={icon} spin={spin}>
      {label ?? text}
    </Chip>
  )
}
