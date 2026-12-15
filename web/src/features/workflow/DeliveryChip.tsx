import { CircleDot, CloudUpload, GitCommitHorizontal, type LucideIcon } from 'lucide-react'
import type { DeliveryStatus } from '../../lib/workflow'

const STATUS: Record<DeliveryStatus, { icon: LucideIcon; tone: string; label: string }> = {
  uncommitted: { icon: CircleDot, tone: 'text-warning', label: 'Uncommitted' },
  committed: { icon: GitCommitHorizontal, tone: 'text-muted-foreground', label: 'Committed' },
  pushed: { icon: CloudUpload, tone: 'text-success', label: 'Pushed' },
}

export function DeliveryChip({ status }: { status: DeliveryStatus }) {
  const { icon: Icon, tone, label } = STATUS[status]
  return (
    <span className={`inline-flex shrink-0 items-center gap-1 text-[12px] ${tone}`}>
      <Icon aria-hidden="true" className="size-3.5" /> {label}
    </span>
  )
}
