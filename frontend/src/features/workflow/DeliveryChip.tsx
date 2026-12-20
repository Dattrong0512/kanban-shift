import { CircleDot, CloudUpload, GitCommitHorizontal, type LucideIcon } from 'lucide-react'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import type { DeliveryStatus } from './workflowApi'

const STATUS: Record<DeliveryStatus, { icon: LucideIcon; tone: ChipTone; label: string }> = {
  uncommitted: { icon: CircleDot, tone: 'warning', label: 'Uncommitted' },
  committed: { icon: GitCommitHorizontal, tone: 'neutral', label: 'Committed' },
  pushed: { icon: CloudUpload, tone: 'success', label: 'Pushed' },
}

export function DeliveryChip({ status }: { status: DeliveryStatus }) {
  const { icon, tone, label } = STATUS[status]
  return (
    <Chip tone={tone} icon={icon} className="shrink-0">
      {label}
    </Chip>
  )
}
