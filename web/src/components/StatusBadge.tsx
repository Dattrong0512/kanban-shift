import { AlertTriangle, CheckCircle2, Clock, Hand, Loader2, PauseCircle, XCircle, type LucideIcon } from 'lucide-react'

/** §17.3: status is always icon + text, never colour alone (D3). */
export type Status = 'running' | 'passed' | 'approved' | 'failed' | 'rejected' | 'blocked' | 'awaiting' | 'queued' | 'interrupted'

const MAP: Record<Status, { icon: LucideIcon; label: string; tone: string; spin?: boolean }> = {
  running: { icon: Loader2, label: 'Running', tone: 'text-running', spin: true },
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'text-success' },
  approved: { icon: CheckCircle2, label: 'Approved', tone: 'text-success' },
  failed: { icon: XCircle, label: 'Failed', tone: 'text-danger' },
  rejected: { icon: XCircle, label: 'Rejected', tone: 'text-danger' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'text-warning' },
  awaiting: { icon: Hand, label: 'Awaiting', tone: 'text-warning' },
  queued: { icon: Clock, label: 'Queued', tone: 'text-muted-foreground' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'text-muted-foreground' },
}

export function StatusBadge({ status, label }: { status: Status; label?: string }) {
  const { icon: Icon, label: text, tone, spin } = MAP[status]
  return (
    <span className={`inline-flex items-center gap-1 rounded-badge border border-border px-1.5 py-px text-[12px] ${tone}`}>
      <Icon aria-hidden="true" className={`size-3.5 ${spin ? 'animate-spin' : ''}`} />
      <span>{label ?? text}</span>
    </span>
  )
}
