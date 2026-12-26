import { SlidersHorizontal } from 'lucide-react'
import { Button, Chip } from '../../shared/ui'
import type { Workflow } from '../workflow/workflowApi'
import { verificationOverall, type LaneResult } from './testLanes'

interface Props {
  tests: LaneResult
  formal: LaneResult
  browser: LaneResult
  workflow?: Workflow | null
  passedCount?: number
  failedCount?: number
  acVerified?: number
  acTotal?: number
  onOpenSettings?: () => void
}

/** Verification header with overall status badge, settings trigger and the three KPI tiles. */
export function TestingSummary({
  tests,
  formal,
  browser,
  workflow = null,
  passedCount = 0,
  failedCount = 0,
  acVerified = 0,
  acTotal = 0,
  onOpenSettings,
}: Props) {
  const badge = verificationOverall({ tests, formal, browser, workflow })

  return (
    <section aria-label="Verification" className="@container flex shrink-0 flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h1 className="text-heading font-semibold text-foreground">Verification</h1>
        <div className="flex items-center gap-2">
          <span role="status">
            <Chip tone={badge.tone} icon={badge.icon} spin={badge.status === 'running'}>
              {badge.label}
            </Chip>
          </span>
          {onOpenSettings && (
            <Button variant="icon" aria-label="Verification settings" onClick={onOpenSettings}>
              <SlidersHorizontal aria-hidden="true" className="size-4" />
            </Button>
          )}
        </div>
      </div>

      <dl aria-label="Verification totals" className="grid grid-cols-1 gap-2.5 @[300px]:grid-cols-3">
        <div className="flex flex-col gap-1 rounded-card border border-border bg-surface px-3.5 py-2.5">
          <dt className="text-meta text-muted-foreground">Passed</dt>
          <dd className="text-heading font-semibold tabular-nums text-success">{passedCount}</dd>
        </div>
        <div className="flex flex-col gap-1 rounded-card border border-border bg-surface px-3.5 py-2.5">
          <dt className="text-meta text-muted-foreground">Failed</dt>
          <dd className="text-heading font-semibold tabular-nums text-danger">{failedCount}</dd>
        </div>
        <div className="flex flex-col gap-1 rounded-card border border-border bg-surface px-3.5 py-2.5">
          <dt className="text-meta text-muted-foreground">AC verified</dt>
          <dd className="text-heading font-semibold tabular-nums text-foreground">
            {acVerified}/{acTotal}
          </dd>
        </div>
      </dl>
    </section>
  )
}
