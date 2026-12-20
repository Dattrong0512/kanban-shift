import { AlertTriangle, Gauge } from 'lucide-react'
import type { ProviderQuota } from '../lib/providers'

const time = (ms: number) =>
  new Date(ms).toLocaleString(undefined, { weekday: 'short', hour: '2-digit', minute: '2-digit' })

/**
 * D5: subscription usage per window (5h, 7d…) as the CLI last reported it. A reached limit is shown as icon + text with
 * the reset time; colour is never the only signal.
 */
export function QuotaMeter({ quota, compact = false }: { quota: ProviderQuota; compact?: boolean }) {
  if (quota.limited) {
    return (
      <span role="status" className="inline-flex items-center gap-1 font-semibold text-danger">
        <AlertTriangle aria-hidden="true" className="size-3.5" /> Usage limit reached
        {quota.resetsAt !== null && <span className="font-normal"> · resets {time(quota.resetsAt)}</span>}
      </span>
    )
  }

  return (
    <span className="inline-flex flex-wrap items-center gap-2" title={`Reported ${time(quota.updatedAt)}`}>
      {!compact && <Gauge aria-hidden="true" className="size-3.5 text-muted-foreground" />}
      {quota.windows.map((w) => {
        const pct = Math.max(0, Math.min(100, Math.round(w.usedPercent)))
        const tone = pct >= 90 ? 'bg-danger' : pct >= 70 ? 'bg-warning' : 'bg-primary'

        return (
          <span key={w.name} className="inline-flex items-center gap-1" aria-label={`${w.name} window ${pct}% used`}>
            <span aria-hidden="true" className="text-muted-foreground">
              {w.name}
            </span>
            {!compact && (
              <span aria-hidden="true" className="inline-block h-1.5 w-14 overflow-hidden rounded-full bg-muted">
                <span className={`block h-full ${tone}`} style={{ width: `${pct}%` }} />
              </span>
            )}
            <span aria-hidden="true" className="tabular-nums">
              {pct}%
            </span>
          </span>
        )
      })}
      {quota.usingOverage && (
        <span className="inline-flex items-center gap-1 text-warning">
          <AlertTriangle aria-hidden="true" className="size-3.5" /> Using overage
        </span>
      )}
    </span>
  )
}
