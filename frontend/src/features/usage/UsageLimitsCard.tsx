import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { progressTone, windowDisplayLabel, windowSortRank } from './quotaWindows'
import { formatResetCountdown, type ProviderQuotaSummary } from './usageApi'
import { ProgressTrack } from './UsageCharts'

export interface UsageLimitsCardProps {
  quotas: readonly ProviderQuotaSummary[]
  nowMs: number
  onShowQuota?: () => void
}

/** What is left of every plan limit that a provider reported. Hidden when none did. */
export function UsageLimitsCard({ quotas, nowMs, onShowQuota }: UsageLimitsCardProps) {
  const limits = quotas.flatMap((entry) =>
    [...(entry.quota?.windows ?? [])]
      .sort((a, b) => windowSortRank(a.name) - windowSortRank(b.name))
      .map((window) => ({ entry, window })))
  if (limits.length === 0) {
    return null
  }

  return (
    <Card as="section" aria-label="Limits left" className="flex flex-col gap-3 p-4">
      <div className="flex items-center justify-between gap-2">
        <h2 className="m-0 text-ui font-semibold text-foreground">Limits left</h2>
        {onShowQuota && (
          <Button variant="secondary" onClick={onShowQuota} className="h-8 px-3 text-ui">
            Details
          </Button>
        )}
      </div>
      <ul className="m-0 grid list-none grid-cols-1 gap-x-6 gap-y-3 p-0 sm:grid-cols-2 lg:grid-cols-3">
        {limits.map(({ entry, window }) => {
          const left = Math.max(0, Math.min(100, 100 - window.usedPercent))
          const reset = formatResetCountdown(window.resetsAt, nowMs)
          const stale = reset?.likelyReset === true
          const amount = stale ? 'Likely reset' : window.limited ? 'Reached' : `${Math.round(left)}% left`
          const label = `${entry.displayName} ${windowDisplayLabel(window.name)}`
          return (
            <li key={`${entry.provider}:${window.name}`} className="flex flex-col gap-1.5">
              <div className="flex items-baseline justify-between gap-2 text-ui">
                <span className="truncate text-foreground" title={label}>{label}</span>
                <span className="shrink-0 font-mono text-code font-semibold tabular-nums text-foreground">
                  {amount}
                </span>
              </div>
              <ProgressTrack
                percent={left}
                tone={stale ? 'muted' : progressTone(window.usedPercent, window.limited)}
                heightClass="h-1.5"
                ariaLabel={`${label}: ${amount}`}
              />
              <span className="text-meta text-muted-foreground">{stale ? 'Refresh to read the new value' : reset?.text}</span>
            </li>
          )
        })}
      </ul>
    </Card>
  )
}
