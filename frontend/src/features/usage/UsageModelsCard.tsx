import { useMemo } from 'react'
import { AlertTriangle, CheckCircle2, MinusCircle, XCircle } from 'lucide-react'
import { Card } from '../../shared/ui/Card'
import { HealthBars } from './HealthBars'
import {
  formatCompactTokens,
  formatPercent,
  formatProviderName,
  formatUsd,
  type ModelHealthRow,
  type ModelUsageRow,
} from './usageApi'
import { ProgressTrack } from './UsageCharts'

export interface UsageModelsCardProps {
  byModel: readonly ModelUsageRow[]
  modelHealth: readonly ModelHealthRow[]
}

const HEAD = 'border-b border-border px-2 py-1.5 text-meta font-semibold text-muted-foreground'
const CELL = 'border-b border-border px-2 py-2.5 align-middle'
const NUMBER = `${CELL} text-right font-mono text-code tabular-nums text-foreground`

const LEGEND = [
  { label: 'All succeeded', Icon: CheckCircle2, className: 'text-success' },
  { label: 'Some failed or rate-limited', Icon: AlertTriangle, className: 'text-warning' },
  { label: 'All failed', Icon: XCircle, className: 'text-danger' },
  { label: 'No requests', Icon: MinusCircle, className: 'text-muted-foreground' },
] as const

function SuccessRate({ row }: { row: ModelUsageRow }) {
  if (row.requests === 0) {
    return <span className="text-muted-foreground">—</span>
  }

  const rate = (row.successCount / row.requests) * 100
  const Icon = rate >= 95 ? CheckCircle2 : rate >= 50 ? AlertTriangle : XCircle
  const tone = rate >= 95 ? 'text-success' : rate >= 50 ? 'text-warning' : 'text-danger'
  return (
    <span className="inline-flex items-center gap-1" title={`${row.successCount} ok, ${row.errorCount} failed`}>
      <Icon aria-hidden="true" className={`size-3.5 ${tone}`} />
      {Math.round(rate)}%
    </span>
  )
}

/** One row per model: how much it did, how often it worked, what it cost and when. */
export function UsageModelsCard({ byModel, modelHealth }: UsageModelsCardProps) {
  const buckets = useMemo(
    () => new Map(modelHealth.map((row) => [`${row.provider}:${row.model}`, row.buckets])),
    [modelHealth],
  )
  const rows = useMemo(
    () => [...byModel].sort((a, b) => b.totalTokens - a.totalTokens || b.requests - a.requests),
    [byModel],
  )

  return (
    <Card as="section" aria-label="Models" className="flex flex-col gap-3 p-4">
      <h2 className="m-0 text-ui font-semibold text-foreground">Models</h2>
      {rows.length === 0 ? (
        <p className="m-0 text-ui text-muted-foreground">No model activity recorded in the selected period.</p>
      ) : (
        <>
          <div className="overflow-x-auto">
            <table className="w-full border-collapse text-ui">
              <thead>
                <tr>
                  <th className={`${HEAD} text-left`}>Model</th>
                  <th className={`${HEAD} text-right`}>Requests</th>
                  <th className={`${HEAD} text-right`}>Success</th>
                  <th className={`${HEAD} text-right`}>Tokens</th>
                  <th className={`${HEAD} w-36 text-left`}>Share of tokens</th>
                  <th className={`${HEAD} text-right`}>Cost</th>
                  <th className={`${HEAD} w-56 text-left`}>Requests over time</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((row) => {
                  const key = `${row.provider}:${row.model}`
                  const share = formatPercent(row.sharePercent)
                  return (
                    <tr key={key} className="hover:bg-surface/70">
                      <td className={CELL}>
                        <span className="block font-mono text-code text-foreground">{row.model}</span>
                        <span className="text-meta text-muted-foreground">{formatProviderName(row.provider)}</span>
                      </td>
                      <td className={NUMBER}>{row.requests.toLocaleString()}</td>
                      <td className={NUMBER}><SuccessRate row={row} /></td>
                      <td
                        className={NUMBER}
                        title={`${formatCompactTokens(row.inputTokens)} input, ${formatCompactTokens(row.outputTokens)} output`}
                      >
                        {formatCompactTokens(row.totalTokens)}
                      </td>
                      <td className={CELL}>
                        <div className="flex items-center gap-2">
                          <ProgressTrack percent={row.sharePercent} heightClass="h-1.5" ariaLabel={`${row.model}: ${share} of tokens`} />
                          <span className="w-12 shrink-0 text-right font-mono text-code tabular-nums text-foreground">{share}</span>
                        </div>
                      </td>
                      <td className={NUMBER}>{formatUsd(row.costUsd)}</td>
                      <td className={CELL}><HealthBars model={row.model} buckets={buckets.get(key) ?? []} /></td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
          </div>
          <div className="flex flex-wrap items-center gap-4 text-meta text-muted-foreground">
            {LEGEND.map(({ label, Icon, className }) => (
              <span key={label} className="inline-flex items-center gap-1.5">
                <Icon aria-hidden="true" className={`size-3.5 ${className}`} />
                {label}
              </span>
            ))}
          </div>
        </>
      )}
    </Card>
  )
}
