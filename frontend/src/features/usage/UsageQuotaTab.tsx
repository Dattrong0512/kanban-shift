import { useMemo } from 'react'
import {
  AlertTriangle,
  BadgeCheck,
  Clock,
  Layers,
  Receipt,
  RefreshCw,
  RotateCcw,
  TrendingUp,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Chip } from '../../shared/ui/Chip'
import {
  formatCompactTokens,
  formatProviderName,
  formatRelativeAgo,
  formatResetCountdown,
  formatShortDateTime,
  formatUsd,
  type ModelUsageRow,
  type ProviderQuotaSummary,
  type QuotaSnapshot,
  type QuotaSnapshotWindow,
} from './usageApi'
import { computeWindowPacePercent } from './usageDerive'
import { ProgressTrack } from './UsageCharts'

export interface UsageQuotaTabProps {
  generatedAt: number
  quotas: readonly ProviderQuotaSummary[]
  quotaSnapshots: readonly QuotaSnapshot[]
  byModel: readonly ModelUsageRow[]
  refreshingQuota: boolean
  onRefreshQuota: () => void
}

function windowDisplayLabel(name: string): string {
  const lower = name.trim().toLowerCase()

  if (lower === '7d' || lower.includes('week')) {
    return 'Weekly limit'
  }

  if (lower === '5h' || lower.includes('5-hour') || lower.includes('5 hour')) {
    return '5-hour limit'
  }

  return `${name} limit`
}

function windowSortRank(name: string): number {
  const lower = name.trim().toLowerCase()

  if (lower === '7d' || lower.includes('week')) {
    return 0
  }

  if (lower === '5h' || lower.includes('5-hour') || lower.includes('5 hour')) {
    return 1
  }

  return 2
}

function progressTone(usedPercent: number, limited: boolean): 'primary' | 'warning' | 'danger' {
  if (limited || usedPercent >= 95) {
    return 'danger'
  }

  if (usedPercent >= 80) {
    return 'warning'
  }

  return 'primary'
}

function formatPlanLabel(plan: string): string {
  const trimmed = plan.trim()

  if (trimmed.length === 0) {
    return ''
  }

  if (trimmed.length <= 4 && trimmed === trimmed.toLowerCase()) {
    return trimmed.charAt(0).toUpperCase() + trimmed.slice(1)
  }

  return trimmed
}

export function UsageQuotaTab({
  generatedAt,
  quotas,
  quotaSnapshots,
  byModel,
  refreshingQuota,
  onRefreshQuota,
}: UsageQuotaTabProps) {
  const providerTotals = useMemo(() => {
    const totals = new Map<string, { tokens: number; costUsd: number | null }>()

    for (const row of byModel) {
      const prev = totals.get(row.provider) ?? { tokens: 0, costUsd: null }
      const nextCost =
        row.costUsd !== null ? (prev.costUsd ?? 0) + row.costUsd : prev.costUsd
      totals.set(row.provider, {
        tokens: prev.tokens + row.totalTokens,
        costUsd: nextCost,
      })
    }

    return totals
  }, [byModel])

  const detectedPlans = useMemo(() => {
    const plans: Array<{ key: string; label: string }> = []

    for (const entry of quotas) {
      const plan = entry.quota?.plan?.trim()

      if (plan) {
        plans.push({
          key: entry.provider,
          label: `${entry.displayName} · ${formatPlanLabel(plan)}`,
        })
      }
    }

    return plans
  }, [quotas])

  return (
    <div className="flex flex-col gap-5">
      {/* Subscription plan card */}
      <section aria-label="Subscription" className="flex flex-col gap-2.5">
        <h2 className="m-0 text-[15px] font-semibold text-foreground">Subscription</h2>
        <Card className="flex flex-wrap items-center justify-between gap-3 px-4 py-3.5">
          <div className="flex flex-col gap-0.5">
            <span className="text-[14px] font-medium text-foreground">Plan</span>
            <span className="text-[12.5px] text-muted-foreground">
              Detected local CLI subscription plans and rate-limit windows
            </span>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            {detectedPlans.length > 0 ? (
              detectedPlans.map((item) => (
                <span
                  key={item.key}
                  className="inline-flex items-center gap-1.5 rounded-pill border border-primary/35 bg-primary/10 px-3 py-1 text-[13px] font-medium text-foreground"
                >
                  <BadgeCheck aria-hidden="true" className="size-4 text-primary" />
                  <span>{item.label}</span>
                </span>
              ))
            ) : (
              <span className="rounded-pill border border-border bg-surface px-3 py-1 text-[12.5px] text-muted-foreground">
                No subscription plan reported yet
              </span>
            )}

            <Button
              variant="secondary"
              onClick={onRefreshQuota}
              disabled={refreshingQuota}
              className="h-8 px-3 text-[12.5px]"
            >
              <RefreshCw
                aria-hidden="true"
                className={`size-3.5 ${refreshingQuota ? 'animate-spin' : ''}`}
              />
              <span>{refreshingQuota ? 'Refreshing…' : 'Refresh quota'}</span>
            </Button>
          </div>
        </Card>
      </section>

      {/* Per-provider spacious 2-column quota limit cards */}
      <section aria-label="Provider quota limits" className="flex flex-col gap-3.5">
        {quotas.length === 0 ? (
          <Card className="p-4">
            <p className="m-0 text-[13px] text-muted-foreground">
              No providers configured. Add or sign into Claude Code, Codex, or Gemini CLI in Settings.
            </p>
          </Card>
        ) : (
          quotas.map((entry) => {
            const quota = entry.quota
            const providerUsage = providerTotals.get(entry.provider)
            const orderedWindows: QuotaSnapshotWindow[] = quota
              ? [...quota.windows]
                  .sort((a, b) => windowSortRank(a.name) - windowSortRank(b.name))
                  .map((w) => ({
                    name: w.name,
                    usedPercent: w.usedPercent,
                    resetsAt: w.resetsAt,
                    limited: w.limited,
                  }))
              : []

            return (
              <Card key={entry.provider} className="flex flex-col gap-4 p-5">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex items-center gap-2">
                    <h3 className="m-0 text-[15px] font-semibold text-foreground">{entry.displayName}</h3>
                    {quota?.plan && (
                      <span className="rounded-pill border border-border bg-surface px-2.5 py-0.5 text-[12px] font-medium text-muted-foreground">
                        {formatPlanLabel(quota.plan)}
                      </span>
                    )}
                  </div>

                  <div className="flex flex-wrap items-center gap-2">
                    {quota?.limited && (
                      <Chip tone="danger" icon={AlertTriangle} className="text-[12px]">
                        Usage limit reached
                      </Chip>
                    )}
                    {quota?.usingOverage && (
                      <Chip tone="warning" icon={AlertTriangle} className="text-[12px]">
                        Using overage
                      </Chip>
                    )}
                    {quota && (
                      <span className="text-[12px] text-muted-foreground">
                        Observed {formatRelativeAgo(quota.updatedAt, generatedAt)}
                      </span>
                    )}
                  </div>
                </div>

                {!quota || orderedWindows.length === 0 ? (
                  <p className="m-0 text-[13px] text-muted-foreground">
                    Subscription limits appear here once {entry.displayName} reports quota during a session or refresh.
                  </p>
                ) : (
                  <div className="grid grid-cols-1 gap-6 md:grid-cols-2">
                    {orderedWindows.map((win) => {
                      const pct = Math.max(0, Math.min(100, win.usedPercent))
                      const isWeekly = windowSortRank(win.name) === 0
                      const label = windowDisplayLabel(win.name)
                      const pace = computeWindowPacePercent(win.name, win.resetsAt, win.pacePercent, generatedAt)
                      const tone = progressTone(pct, win.limited || quota.limited)
                      const tokensToShow =
                        win.tokensUsed !== undefined && win.tokensUsed !== null
                          ? win.tokensUsed
                          : isWeekly && providerUsage
                            ? providerUsage.tokens
                            : null
                      const costToShow =
                        win.costUsd !== undefined && win.costUsd !== null
                          ? win.costUsd
                          : isWeekly && providerUsage
                            ? providerUsage.costUsd
                            : null

                      return (
                        <div key={win.name} className="flex flex-col gap-2">
                          <div className="flex items-center justify-between gap-2 text-[13px]">
                            <span className="font-medium text-foreground">{label}</span>
                            <span className="inline-flex items-center gap-1 font-mono font-semibold tabular-nums text-foreground">
                              <span>{pct.toFixed(1)}%</span>
                              {tone === 'danger' ? (
                                <AlertTriangle aria-hidden="true" className="size-3.5 text-danger" />
                              ) : (
                                <TrendingUp aria-hidden="true" className="size-3.5 text-muted-foreground" />
                              )}
                            </span>
                          </div>

                          <ProgressTrack
                            percent={pct}
                            pacePercent={pace}
                            tone={tone}
                            ariaLabel={`${entry.displayName} ${label} ${pct.toFixed(1)}% used`}
                          />

                          <div className="flex flex-wrap items-center justify-between gap-2 text-[12px] text-muted-foreground">
                            <span className="inline-flex items-center gap-3 font-mono tabular-nums">
                              <span className="inline-flex items-center gap-1" title="Tokens observed">
                                <Layers aria-hidden="true" className="size-3" />
                                <span>{tokensToShow !== null ? formatCompactTokens(tokensToShow) : '—'}</span>
                              </span>
                              <span className="inline-flex items-center gap-1" title="Cost observed">
                                <Receipt aria-hidden="true" className="size-3" />
                                <span>{formatUsd(costToShow)}</span>
                              </span>
                            </span>

                            <span className="inline-flex items-center gap-1 font-mono tabular-nums">
                              <Clock aria-hidden="true" className="size-3" />
                              <span>{win.resetsAt !== null ? formatShortDateTime(win.resetsAt) : '—'}</span>
                            </span>
                          </div>
                        </div>
                      )
                    })}
                  </div>
                )}
              </Card>
            )
          })
        )}
      </section>

      {/* Local offline quota snapshots */}
      <section aria-label="Local offline quota snapshots" className="flex flex-col gap-3">
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <h2 className="m-0 text-[15px] font-semibold text-foreground">Local offline quota snapshots</h2>
          <span className="text-[12.5px] text-muted-foreground">
            Passive local observations only; zero extra requests
          </span>
        </div>

        {quotaSnapshots.length === 0 ? (
          <Card className="p-4">
            <p className="m-0 text-[13px] text-muted-foreground">
              No local quota snapshots observed yet. Snapshots are captured automatically when sessions report limits.
            </p>
          </Card>
        ) : (
          <div className="flex flex-col gap-3">
            {quotaSnapshots.map((snapshot, index) => {
              const orderedWindows = [...snapshot.windows].sort(
                (a, b) => windowSortRank(a.name) - windowSortRank(b.name),
              )

              return (
                <Card
                  key={`${snapshot.provider}:${snapshot.profileId ?? snapshot.accountLabel}:${index}`}
                  className="flex flex-col gap-3.5 p-4"
                >
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="flex flex-col gap-0.5">
                      <span className="text-[14px] font-semibold text-foreground">{snapshot.accountLabel}</span>
                      <span className="text-[12.5px] text-muted-foreground">
                        {formatProviderName(snapshot.provider)}
                        {snapshot.plan ? ` · ${formatPlanLabel(snapshot.plan)}` : ''}
                      </span>
                    </div>
                    <span className="text-[12.5px] text-muted-foreground">
                      Observed {formatRelativeAgo(snapshot.observedAtMs, generatedAt)}
                    </span>
                  </div>

                  {orderedWindows.length > 0 && (
                    <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                      {orderedWindows.map((win) => {
                        const pct = Math.max(0, Math.min(100, win.usedPercent))
                        const countdown = formatResetCountdown(win.resetsAt, generatedAt)
                        const isLikelyReset = countdown?.likelyReset === true
                        const label = windowDisplayLabel(win.name)
                        const tone = isLikelyReset ? 'muted' : progressTone(pct, win.limited)

                        return (
                          <div
                            key={win.name}
                            className="flex flex-col gap-2 rounded-input border border-border bg-surface p-3.5"
                          >
                            <div className="flex flex-wrap items-center justify-between gap-2 text-[12.5px]">
                              <span className="font-medium text-foreground">{label}</span>
                              <div className="flex items-center gap-2">
                                <span
                                  className={`font-mono font-semibold tabular-nums ${
                                    isLikelyReset ? 'text-muted-foreground' : 'text-foreground'
                                  }`}
                                >
                                  {pct.toFixed(1)}%
                                </span>
                                {isLikelyReset && (
                                  <span className="inline-flex items-center gap-1 rounded-pill border border-border bg-muted px-2 py-0.5 text-[12px] font-medium text-muted-foreground">
                                    <RotateCcw aria-hidden="true" className="size-3" />
                                    <span>Likely reset</span>
                                  </span>
                                )}
                              </div>
                            </div>

                            <ProgressTrack
                              percent={pct}
                              tone={tone}
                              heightClass="h-1.5"
                              ariaLabel={`${snapshot.accountLabel} ${label} ${pct.toFixed(1)}%`}
                            />

                            {countdown && !isLikelyReset && (
                              <span className="text-[12px] text-muted-foreground">{countdown.text}</span>
                            )}
                          </div>
                        )
                      })}
                    </div>
                  )}
                </Card>
              )
            })}
          </div>
        )}
      </section>
    </div>
  )
}
