import { useMemo, useRef, useState } from 'react'
import { ArrowLeftRight, CheckCircle2, FolderKanban, Layers, Receipt, XCircle } from 'lucide-react'
import { Card } from '../../shared/ui/Card'
import {
  formatAgentLabel,
  formatCompactTokens,
  formatPercent,
  formatShortDateTime,
  formatUsd,
  type ModelHealthRow,
  type ModelUsageRow,
  type ProjectUsageRow,
  type ProviderQuotaSummary,
  type TicketUsageRow,
  type UsageBreakdown,
  type UsageFailure,
  type UsageHeatmapBucket,
  type UsageOverview,
} from './usageApi'
import { UsageStepsCard } from './UsageStepsCard'
import { ChartTip, MiniSparkline, ProgressTrack } from './UsageCharts'
import { UsageFailuresCard } from './UsageFailuresCard'
import { UsageLimitsCard } from './UsageLimitsCard'
import { UsageModelsCard } from './UsageModelsCard'

type MetricMode = 'tokens' | 'requests' | 'cost'

const METRIC_OPTIONS: ReadonlyArray<{ id: MetricMode; label: string }> = [
  { id: 'tokens', label: 'Tokens' },
  { id: 'requests', label: 'Requests' },
  { id: 'cost', label: 'Cost' },
]

export interface UsageOverviewTabProps {
  days: number
  overview: UsageOverview
  heatmap: readonly UsageHeatmapBucket[]
  modelHealth: readonly ModelHealthRow[]
  byModel: readonly ModelUsageRow[]
  byProject: readonly ProjectUsageRow[]
  byTicket: readonly TicketUsageRow[]
  breakdown?: UsageBreakdown | null
  quotas?: readonly ProviderQuotaSummary[]
  failures?: readonly UsageFailure[]
  onShowErrors?: () => void
  onShowQuota?: () => void
  onOpenTicket?: (ticketId: string) => void
  onSelectProject?: (projectId: string) => void
}

function metricValue(bucket: UsageHeatmapBucket, mode: MetricMode): number {
  if (mode === 'requests') {
    return bucket.requests
  }

  if (mode === 'cost') {
    return bucket.costUsd !== null && Number.isFinite(bucket.costUsd) ? bucket.costUsd : 0
  }

  return bucket.tokens
}

function formatMetricValue(value: number, mode: MetricMode): string {
  if (mode === 'requests') {
    return `${Math.round(value).toLocaleString()} req`
  }

  if (mode === 'cost') {
    return formatUsd(value > 0 ? value : null)
  }

  return `${formatCompactTokens(value)} tokens`
}

function intensityClass(value: number, max: number): string {
  if (value <= 0 || max <= 0) {
    return 'bg-muted/80 border border-border/50'
  }

  const ratio = value / max

  if (ratio <= 0.25) {
    return 'bg-primary/25'
  }

  if (ratio <= 0.5) {
    return 'bg-primary/50'
  }

  if (ratio <= 0.75) {
    return 'bg-primary/75'
  }

  return 'bg-primary'
}

function MetricToggle({
  value,
  onChange,
  ariaLabel,
}: {
  value: MetricMode
  onChange: (next: MetricMode) => void
  ariaLabel: string
}) {
  return (
    <div role="group" aria-label={ariaLabel} className="inline-flex rounded-pill border border-border bg-surface p-0.5">
      {METRIC_OPTIONS.map((option) => {
        const selected = value === option.id

        return (
          <button
            key={option.id}
            type="button"
            aria-pressed={selected}
            onClick={() => onChange(option.id)}
            className={`cursor-pointer rounded-pill px-2.5 py-1 text-meta transition-colors duration-150 ease-out ${
              selected ? 'bg-card font-semibold text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
            }`}
          >
            {option.label}
          </button>
        )
      })}
    </div>
  )
}

export function UsageOverviewTab({
  days,
  overview,
  heatmap,
  modelHealth,
  byModel,
  byProject,
  byTicket,
  breakdown = null,
  quotas = [],
  failures = [],
  onShowErrors,
  onShowQuota,
  onOpenTicket,
  onSelectProject,
}: UsageOverviewTabProps) {
  const [heatmapMetric, setHeatmapMetric] = useState<MetricMode>('tokens')
  const heatmapRef = useRef<HTMLDivElement>(null)
  const [inspectedCell, setInspectedCell] = useState<{ index: number; xPercent: number; topPx: number } | null>(null)
  const [breakdownMetric, setBreakdownMetric] = useState<MetricMode>('tokens')

  const maxHeatmapValue = useMemo(() => {
    let max = 0

    for (const bucket of heatmap) {
      const val = metricValue(bucket, heatmapMetric)

      if (val > max) {
        max = val
      }
    }

    return max
  }, [heatmap, heatmapMetric])

  const isDenseMatrix = heatmap.length >= 28

  const axisLabels = useMemo(() => {
    if (heatmap.length === 0) {
      return []
    }

    const columnCount = isDenseMatrix ? Math.ceil(heatmap.length / 7) : heatmap.length
    const maxLabels = columnCount <= 8 ? 2 : Math.min(5, Math.max(2, Math.floor(columnCount / 3)))
    const labelCount = Math.min(maxLabels, heatmap.length)
    const indices = new Set<number>()

    for (let i = 0; i < labelCount; i += 1) {
      const idx =
        labelCount === 1 ? 0 : Math.round((i / (labelCount - 1)) * (heatmap.length - 1))
      indices.add(idx)
    }

    return [...indices]
      .sort((a, b) => a - b)
      .map((idx) => ({
        key: `${idx}:${heatmap[idx]?.bucketStartMs ?? idx}`,
        label: heatmap[idx]?.label ?? '',
      }))
  }, [heatmap, isDenseMatrix])

  const sortedProjects = useMemo(() => {
    return [...byProject].sort((a, b) => {
      if (breakdownMetric === 'requests') {
        return b.requests - a.requests
      }

      if (breakdownMetric === 'cost') {
        return (b.costUsd ?? -1) - (a.costUsd ?? -1)
      }

      return b.tokens - a.tokens
    })
  }, [byProject, breakdownMetric])

  const maxProjectMetric = useMemo(() => {
    let max = 0

    for (const project of sortedProjects) {
      const value =
        breakdownMetric === 'requests'
          ? project.requests
          : breakdownMetric === 'cost'
            ? (project.costUsd ?? 0)
            : project.tokens

      if (value > max) {
        max = value
      }
    }

    return max
  }, [sortedProjects, breakdownMetric])

  const sortedTickets = useMemo(() => {
    return [...byTicket].sort((a, b) => {
      if (breakdownMetric === 'requests') {
        return b.turns - a.turns
      }

      if (breakdownMetric === 'cost') {
        return (b.reportedCostUsd ?? -1) - (a.reportedCostUsd ?? -1)
      }

      return b.totalTokens - a.totalTokens
    })
  }, [byTicket, breakdownMetric])

  const inspectedBucket = inspectedCell !== null ? (heatmap[inspectedCell.index] ?? null) : null
  const periodText = days === 1 ? 'last 24 hours' : `last ${days} days`

  const inspectCell = (index: number, cell: HTMLElement) => {
    const box = heatmapRef.current?.getBoundingClientRect()
    const at = cell.getBoundingClientRect()

    if (box) {
      setInspectedCell({
        index,
        xPercent: box.width > 0 ? ((at.left + at.width / 2 - box.left) / box.width) * 100 : 0,
        topPx: at.top - box.top,
      })
    }
  }

  const sparkline = { startMs: overview.periodStartMs, endMs: overview.periodEndMs }

  return (
    <div className="flex flex-col gap-4">
      <UsageLimitsCard quotas={quotas} nowMs={overview.periodEndMs} onShowQuota={onShowQuota} />

      {/* 3 top KPI cards with subtle bottom sparklines */}
      <section aria-label="Usage overview" className="grid grid-cols-1 gap-3.5 md:grid-cols-3">
        <Card className="flex flex-col justify-between gap-3 p-4">
          <div className="flex items-start justify-between gap-2">
            <div>
              <div className="text-ui font-medium text-muted-foreground">Request count</div>
              <div className="mt-1 font-mono text-heading font-semibold leading-tight tracking-tight tabular-nums text-foreground">
                {overview.requestCount.toLocaleString()}
              </div>
            </div>
            <span
              aria-hidden="true"
              className="inline-flex size-8 shrink-0 items-center justify-center rounded-[8px] border border-border bg-surface text-primary"
            >
              <ArrowLeftRight className="size-4" />
            </span>
          </div>

          <div className="flex flex-wrap items-center gap-3 text-meta tabular-nums">
            <span className="inline-flex items-center gap-1 text-success">
              <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="font-medium">{overview.successCount.toLocaleString()} Success</span>
            </span>
            <span className="inline-flex items-center gap-1 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="font-medium">{overview.errorCount.toLocaleString()} Error</span>
            </span>
          </div>

          <MiniSparkline {...sparkline} values={overview.requestSparkline} label="Request count trend" format={(v) => formatMetricValue(v, 'requests')} />
        </Card>

        <Card className="flex flex-col justify-between gap-3 p-4">
          <div className="flex items-start justify-between gap-2">
            <div>
              <div className="text-ui font-medium text-muted-foreground">Total tokens</div>
              <div className="mt-1 font-mono text-heading font-semibold leading-tight tracking-tight tabular-nums text-foreground">
                {formatCompactTokens(overview.totalTokens)}
              </div>
            </div>
            <span
              aria-hidden="true"
              className="inline-flex size-8 shrink-0 items-center justify-center rounded-[8px] border border-border bg-surface text-primary"
            >
              <Layers className="size-4" />
            </span>
          </div>

          <div className="flex flex-col gap-0.5 text-meta tabular-nums text-muted-foreground">
            <div>
              {formatCompactTokens(overview.inputTokens)} Input / {formatCompactTokens(overview.outputTokens)} Output
            </div>
            <div>
              Cache hit{' '}
              {overview.cacheHitPercent !== null ? (
                <>
                  <span className="font-semibold text-success">{formatPercent(overview.cacheHitPercent)}</span>{' '}
                  <span>({formatCompactTokens(overview.cacheReadTokens)})</span>
                </>
              ) : (
                <span>—</span>
              )}
            </div>
          </div>

          <MiniSparkline {...sparkline} values={overview.tokenSparkline} label="Total tokens trend" format={(v) => formatMetricValue(v, 'tokens')} />
        </Card>

        <Card className="flex flex-col justify-between gap-3 p-4">
          <div className="flex items-start justify-between gap-2">
            <div>
              <div className="text-ui font-medium text-muted-foreground">Cost</div>
              <div className="mt-1 font-mono text-heading font-semibold leading-tight tracking-tight tabular-nums text-foreground">
                {formatUsd(overview.totalCostUsd)}
              </div>
            </div>
            <span
              aria-hidden="true"
              className="inline-flex size-8 shrink-0 items-center justify-center rounded-[8px] border border-border bg-surface text-primary"
            >
              <Receipt className="size-4" />
            </span>
          </div>

          <div className="text-meta tabular-nums text-muted-foreground">
            <div>API cost estimate · Subscription charges may differ.</div>
            Priced {overview.pricedRequests.toLocaleString()} / {overview.totalRequests.toLocaleString()} requests
          </div>

          <MiniSparkline {...sparkline} values={overview.costSparkline} label="Cost trend" format={formatUsd} />
        </Card>
      </section>

      {/* Usage heatmap */}
      <Card as="section" aria-label="Usage heatmap" className="flex flex-col gap-3 p-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="m-0 text-ui font-semibold text-foreground">Usage heatmap</h2>
          <MetricToggle
            value={heatmapMetric}
            onChange={setHeatmapMetric}
            ariaLabel="Heatmap metric"
          />
        </div>

        {heatmap.length === 0 ? (
          <div className="flex h-[112px] items-center justify-center text-ui text-muted-foreground">
            No activity recorded in the selected period.
          </div>
        ) : (
          <div ref={heatmapRef} className="relative">
            {inspectedBucket && inspectedCell && (
              <ChartTip xPercent={inspectedCell.xPercent} topPx={inspectedCell.topPx}>
                <span className="font-mono text-code font-semibold tabular-nums text-foreground">
                  {formatMetricValue(metricValue(inspectedBucket, heatmapMetric), heatmapMetric)}
                </span>
                <span className="tabular-nums">
                  {METRIC_OPTIONS.filter((option) => option.id !== heatmapMetric)
                    .map((option) => formatMetricValue(metricValue(inspectedBucket, option.id), option.id))
                    .join(' · ')}
                </span>
                <span className="tabular-nums">{inspectedBucket.label}</span>
              </ChartTip>
            )}
            <div className="overflow-x-auto pb-1">
              <div className="inline-flex flex-col gap-2">
                <div
                  role="grid"
                  aria-label={`Usage heatmap by ${heatmapMetric}`}
                  className={
                    isDenseMatrix
                      ? 'inline-grid w-fit auto-cols-max grid-flow-col grid-rows-7 gap-[3px]'
                      : 'inline-grid w-fit auto-cols-max grid-flow-col gap-1.5'
                  }
                >
                  {heatmap.map((bucket, idx) => {
                    const value = metricValue(bucket, heatmapMetric)
                    const description = `${bucket.label} (${formatShortDateTime(bucket.bucketStartMs)}): ${formatCompactTokens(bucket.tokens)} tokens, ${bucket.requests} requests, ${formatUsd(bucket.costUsd)}`

                    return (
                      <button
                        key={`${bucket.bucketStartMs}:${idx}`}
                        type="button"
                        aria-label={description}
                        onPointerEnter={(event) => inspectCell(idx, event.currentTarget)}
                        onPointerLeave={() => setInspectedCell(null)}
                        onFocus={(event) => inspectCell(idx, event.currentTarget)}
                        onBlur={() => setInspectedCell(null)}
                        className={`cursor-pointer rounded-[3px] hover:outline-2 hover:outline-foreground/60 ${
                          isDenseMatrix ? 'size-[14px]' : 'size-6'
                        } ${intensityClass(value, maxHeatmapValue)}`}
                      />
                    )
                  })}
                </div>

                {axisLabels.length > 0 && (
                  <div
                    aria-hidden="true"
                    className="flex items-center justify-between gap-3 font-mono text-code tabular-nums text-muted-foreground"
                  >
                    {axisLabels.map((item) => (
                      <span key={item.key} className="whitespace-nowrap">
                        {item.label}
                      </span>
                    ))}
                  </div>
                )}
              </div>
            </div>
          </div>
        )}
      </Card>

      <UsageModelsCard byModel={byModel} modelHealth={modelHealth} />

      <UsageFailuresCard failures={failures} onShowErrors={onShowErrors} />

      {breakdown && breakdown.steps.length > 0 && <UsageStepsCard breakdown={breakdown} onOpenTicket={onOpenTicket} />}

      {/* Project usage & By ticket breakdown */}
      <Card as="section" aria-label="Project and ticket usage" className="flex flex-col gap-4 p-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="m-0 text-ui font-semibold text-foreground">Project usage &amp; by ticket</h2>
          <MetricToggle
            value={breakdownMetric}
            onChange={setBreakdownMetric}
            ariaLabel="Breakdown metric"
          />
        </div>

        {sortedProjects.length > 0 && (
          <div aria-label="Project usage" className="flex flex-col gap-2.5 border-b border-border pb-4">
            <div className="flex items-center gap-1.5 text-meta font-semibold text-muted-foreground">
              <FolderKanban aria-hidden="true" className="size-3.5" />
              <span>Project usage</span>
            </div>
            <div className="flex flex-col gap-2.5">
              {sortedProjects.map((project) => {
                const rawValue =
                  breakdownMetric === 'requests'
                    ? project.requests
                    : breakdownMetric === 'cost'
                      ? (project.costUsd ?? 0)
                      : project.tokens
                const pct = maxProjectMetric > 0 ? (rawValue / maxProjectMetric) * 100 : 0
                const displayValue =
                  breakdownMetric === 'requests'
                    ? `${project.requests.toLocaleString()} req`
                    : breakdownMetric === 'cost'
                      ? formatUsd(project.costUsd)
                      : formatCompactTokens(project.tokens)

                return (
                  <div key={project.projectId} className="flex flex-col gap-1">
                    <div className="flex items-center justify-between gap-2 text-ui">
                      <div className="flex min-w-0 items-center gap-2">
                        {onSelectProject ? (
                          <button
                            type="button"
                            onClick={() => onSelectProject(project.projectId)}
                            className="cursor-pointer truncate font-medium text-link hover:underline"
                          >
                            {project.projectName}
                          </button>
                        ) : (
                          <span className="truncate font-medium text-foreground">{project.projectName}</span>
                        )}
                        <span className="shrink-0 text-meta text-muted-foreground">
                          {project.ticketCount} {project.ticketCount === 1 ? 'ticket' : 'tickets'}
                        </span>
                      </div>
                      <span className="shrink-0 font-mono text-code font-medium tabular-nums text-foreground">
                        {displayValue}
                      </span>
                    </div>
                    <ProgressTrack
                      percent={pct}
                      tone="primary"
                      heightClass="h-1.5"
                      ariaLabel={`${project.projectName}: ${displayValue}`}
                    />
                  </div>
                )
              })}
            </div>
          </div>
        )}

        <div aria-label="Usage by ticket" className="flex flex-col gap-2.5">
          <h3 className="m-0 text-meta font-semibold text-muted-foreground">
            By ticket ({periodText})
          </h3>

          {sortedTickets.length === 0 ? (
            <p className="m-0 text-ui text-muted-foreground">
              No ticket usage recorded in the {periodText}.
            </p>
          ) : (
            <div className="overflow-x-auto">
              <table className="w-full border-collapse text-ui">
                <thead>
                  <tr>
                    <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                      Ticket
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                      Agent
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                      Requests
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                      Input
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                      Output
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                      Total
                    </th>
                    <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                      Cost
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {sortedTickets.map((row) => {
                    const rowKey = `${row.ticketId}:${row.provider}:${row.model}`

                    return (
                      <tr key={rowKey} className="hover:bg-surface/70">
                        <td className="border-b border-border px-2 py-2 font-mono text-code text-foreground">
                          {onOpenTicket ? (
                            <button
                              type="button"
                              onClick={() => onOpenTicket(row.ticketId)}
                              title={row.ticketTitle || row.ticketKey}
                              className="cursor-pointer font-mono text-link hover:underline"
                            >
                              {row.ticketKey}
                            </button>
                          ) : (
                            <span title={row.ticketTitle || row.ticketKey}>{row.ticketKey}</span>
                          )}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-foreground">
                          {formatAgentLabel(row.provider, row.model)}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                          {row.turns}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                          {formatCompactTokens(row.inputTokens)}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                          {formatCompactTokens(row.outputTokens)}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-right font-mono font-medium tabular-nums text-foreground">
                          {formatCompactTokens(row.totalTokens)}
                        </td>
                        <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                          {formatUsd(row.reportedCostUsd)}
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
        </div>
      </Card>
    </div>
  )
}
