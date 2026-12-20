import { useCallback, useEffect, useMemo, useState } from 'react'
import { AlertTriangle, BarChart3, Gauge, RefreshCw } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { QuotaMeter } from '../../components/QuotaMeter'
import { apiErrorMessage } from '../../lib/api'
import type { ProviderQuota } from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  buildDailySeries,
  formatAgentLabel,
  formatCompactTokens,
  formatDeltaPercent,
  formatUsd,
  getUsage,
  type DailyBarPoint,
  type UsageResponse,
} from '../../lib/usage'

export interface UsageViewProps {
  realtime?: Realtime | null
  onOpenTicket?: (ticketId: string) => void
  initialDays?: number
}

const DAY_RANGES = [7, 14, 30] as const
const REFRESH_EVENTS = ['SessionChanged', 'ProviderChanged', 'TerminalChanged'] as const

function formatResetTime(ms: number): string {
  return new Date(ms).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })
}

function nextResetTimestamp(quota: ProviderQuota): number | null {
  let earliest: number | null = null

  for (const w of quota.windows) {
    if (w.resetsAt !== null && (earliest === null || w.resetsAt < earliest)) {
      earliest = w.resetsAt
    }
  }

  return earliest
}

function barDescription(point: DailyBarPoint): string {
  if (point.totalTokens <= 0) {
    return `${point.day}: 0 tokens`
  }

  const parts: string[] = []

  if (point.claudeTokens > 0) {
    parts.push(`Claude Code ${formatCompactTokens(point.claudeTokens)}`)
  }

  if (point.codexTokens > 0) {
    parts.push(`Codex ${formatCompactTokens(point.codexTokens)}`)
  }

  if (point.geminiTokens > 0) {
    parts.push(`Gemini CLI ${formatCompactTokens(point.geminiTokens)}`)
  }

  return `${point.day}: ${formatCompactTokens(point.totalTokens)} tokens (${parts.join(', ')})`
}

function pluralize(count: number, singular: string, plural: string): string {
  return count === 1 ? `${count} ${singular}` : `${count} ${plural}`
}

function BarSegment({ percent, className }: { percent: number; className: string }) {
  const clamped = Math.max(2, Math.min(100, Math.round(percent)))

  return (
    <span
      aria-hidden="true"
      ref={(el) => {
        // Height via CSSOM so strict CSP `style-src 'self'` never rejects inline style attributes.
        if (el) {
          el.style.height = `${clamped}%`
        }
      }}
      className={`block w-full rounded-t-[4px] ${className}`}
    />
  )
}

export function UsageView({ realtime = null, onOpenTicket, initialDays = 30 }: UsageViewProps) {
  const [days, setDays] = useState<number>(initialDays)
  const [reloadNonce, setReloadNonce] = useState<number>(0)
  const [result, setResult] = useState<{ key: string | null; data: UsageResponse | null; error: string | null }>({
    key: null,
    data: null,
    error: null,
  })

  const requestKey = `${days}:${reloadNonce}`
  const loading = result.key !== requestKey
  const data = result.data
  const error = result.error

  const refresh = useCallback(() => {
    setReloadNonce((n) => n + 1)
  }, [])

  useRealtimeEvents(realtime, REFRESH_EVENTS, null, refresh)

  useEffect(() => {
    const controller = new AbortController()
    let active = true

    getUsage(days, controller.signal)
      .then((res) => {
        if (!active) {
          return
        }

        setResult({ key: requestKey, data: res, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setResult((prev) => ({
          key: requestKey,
          data: prev.data,
          error: apiErrorMessage(err, 'Could not load usage metrics.'),
        }))
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [days, requestKey])

  const dailySeries = useMemo(() => {
    if (!data) {
      return []
    }

    return buildDailySeries(data.days, data.generatedAt, data.daily)
  }, [data])

  const maxDailyTokens = useMemo(() => {
    let max = 0

    for (const point of dailySeries) {
      if (point.totalTokens > max) {
        max = point.totalTokens
      }
    }

    return max
  }, [dailySeries])

  const hasGeminiTokens = useMemo(() => dailySeries.some((p) => p.geminiTokens > 0), [dailySeries])

  const reportedQuotas = useMemo(() => {
    if (!data) {
      return []
    }

    return data.quotas.filter((entry): entry is typeof entry & { quota: ProviderQuota } => entry.quota !== null)
  }, [data])

  const summary = data?.summary

  return (
    <div className="h-full overflow-y-auto">
      <div className="mx-auto flex max-w-[1180px] flex-col gap-4 p-6">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h1 className="m-0 font-serif text-[24px] font-medium leading-tight text-foreground">Usage</h1>
          <div className="flex items-center gap-2">
            <div role="group" aria-label="Usage window" className="inline-flex rounded-pill border border-border bg-surface p-0.5">
              {DAY_RANGES.map((range) => {
                const selected = days === range

                return (
                  <button
                    key={range}
                    type="button"
                    aria-pressed={selected}
                    onClick={() => setDays(range)}
                    className={`cursor-pointer rounded-pill px-3 py-1 text-[13px] transition-colors duration-150 ease-out ${
                      selected ? 'bg-card font-semibold text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
                    }`}
                  >
                    {range}d
                  </button>
                )
              })}
            </div>
            <Button variant="icon" aria-label="Refresh usage" title="Refresh usage" onClick={refresh} disabled={loading}>
              <RefreshCw aria-hidden="true" className={`size-4 ${loading ? 'animate-spin' : ''}`} />
            </Button>
          </div>
        </div>

        {error && (
          <div role="alert" className="flex items-center gap-2 rounded-card border border-danger/40 bg-card px-4 py-3 text-[13px] text-danger">
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
            <Button variant="secondary" onClick={refresh} className="ml-auto h-8 px-3 text-[13px]">
              Retry
            </Button>
          </div>
        )}

        {!data && loading && (
          <div role="status" className="rounded-card border border-border bg-card p-6 text-[14px] text-muted-foreground">
            Loading usage summary…
          </div>
        )}

        {data && summary && (
          <>
            {/* 4 top summary tiles */}
            <section aria-label="Usage summary" className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
              <Card className="p-3.5">
                <div className="text-[12px] text-muted-foreground">Tokens today</div>
                <div className="mt-0.5 text-[22px] font-semibold tabular-nums text-foreground">{formatCompactTokens(summary.tokensToday)}</div>
                <div className="text-[12px] text-muted-foreground">
                  {pluralize(summary.turnsToday, 'turn', 'turns')} · {pluralize(summary.ticketsToday, 'ticket', 'tickets')}
                </div>
              </Card>

              <Card className="p-3.5">
                <div className="text-[12px] text-muted-foreground">Tokens, 7 days</div>
                <div className="mt-0.5 text-[22px] font-semibold tabular-nums text-foreground">{formatCompactTokens(summary.tokens7Days)}</div>
                <div className="text-[12px] text-muted-foreground">{formatDeltaPercent(summary.tokens7DaysDeltaPercent)}</div>
              </Card>

              <Card className="p-3.5">
                <div className="text-[12px] text-muted-foreground">Reported cost, 7 days</div>
                <div className="mt-0.5 text-[22px] font-semibold tabular-nums text-foreground">{formatUsd(summary.reportedCost7DaysUsd)}</div>
                <div className="text-[12px] text-muted-foreground">Claude Code only</div>
              </Card>

              <Card className="p-3.5">
                <div className="text-[12px] text-muted-foreground">Agents running</div>
                <div className="mt-0.5 text-[22px] font-semibold tabular-nums text-foreground">{summary.agentsRunning}</div>
                <div className="text-[12px] text-muted-foreground">{summary.agentsWaiting} waiting</div>
              </Card>
            </section>

            {/* Daily stacked chart + subscription limit meters */}
            <div className="grid grid-cols-1 gap-3 lg:grid-cols-[1.4fr_1fr]">
              <Card as="section" aria-label="Tokens per day" className="flex flex-col gap-3 p-4">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <h2 className="flex items-center gap-1.5 text-[13px] font-semibold text-muted-foreground">
                    <BarChart3 aria-hidden="true" className="size-4" />
                    <span>Tokens per day</span>
                  </h2>
                  <div className="flex flex-wrap items-center gap-3.5 text-[12px] text-muted-foreground">
                    <span className="inline-flex items-center gap-1.5">
                      <span aria-hidden="true" className="inline-block size-2.5 rounded-[3px] bg-primary" />
                      <span>Claude Code</span>
                    </span>
                    <span className="inline-flex items-center gap-1.5">
                      <span aria-hidden="true" className="inline-block size-2.5 rounded-[3px] bg-running" />
                      <span>Codex</span>
                    </span>
                    {hasGeminiTokens && (
                      <span className="inline-flex items-center gap-1.5">
                        <span aria-hidden="true" className="inline-block size-2.5 rounded-[3px] bg-success" />
                        <span>Gemini CLI</span>
                      </span>
                    )}
                  </div>
                </div>

                {maxDailyTokens === 0 ? (
                  <div className="flex h-[170px] items-center justify-center text-[13px] text-muted-foreground">
                    No token usage recorded in the last {data.days} days.
                  </div>
                ) : (
                  <div>
                    <div role="list" aria-label="Daily token bars" className="flex h-[150px] items-end gap-1.5 pt-2">
                      {dailySeries.map((point) => {
                        const description = barDescription(point)
                        const claudePct = point.claudeTokens > 0 ? (point.claudeTokens / maxDailyTokens) * 100 : 0
                        const codexPct = point.codexTokens > 0 ? (point.codexTokens / maxDailyTokens) * 100 : 0
                        const geminiPct = point.geminiTokens > 0 ? (point.geminiTokens / maxDailyTokens) * 100 : 0

                        return (
                          <div
                            key={point.day}
                            role="listitem"
                            aria-label={description}
                            title={description}
                            className="flex h-full flex-1 flex-col justify-end gap-0.5"
                          >
                            {point.geminiTokens > 0 && <BarSegment percent={geminiPct} className="bg-success" />}
                            {point.codexTokens > 0 && <BarSegment percent={codexPct} className="bg-running" />}
                            {point.claudeTokens > 0 && <BarSegment percent={claudePct} className="bg-primary" />}
                          </div>
                        )
                      })}
                    </div>
                    <div aria-hidden="true" className="mt-1.5 flex gap-1.5 font-mono text-[12px] text-muted-foreground">
                      {dailySeries.map((point, index) => {
                        const step = dailySeries.length <= 14 ? 1 : 3
                        const showLabel = index % step === 0 || index === dailySeries.length - 1

                        return (
                          <span key={point.day} className="flex-1 text-center tabular-nums">
                            {showLabel ? point.label : ''}
                          </span>
                        )
                      })}
                    </div>
                  </div>
                )}
              </Card>

              <Card as="section" aria-label="Subscription limits" className="flex flex-col gap-3 p-4">
                <h2 className="flex items-center gap-1.5 text-[13px] font-semibold text-muted-foreground">
                  <Gauge aria-hidden="true" className="size-4" />
                  <span>Subscription limits</span>
                </h2>

                {reportedQuotas.length === 0 ? (
                  <p className="m-0 text-[13px] text-muted-foreground">
                    Subscription limits appear here once Claude Code or Codex reports quota during a session.
                  </p>
                ) : (
                  <div className="flex flex-col gap-3">
                    {reportedQuotas.map((entry) => {
                      const resetAt = !entry.quota.limited ? nextResetTimestamp(entry.quota) : null

                      return (
                        <div key={entry.provider} className="flex flex-col gap-1 border-b border-border pb-2.5 last:border-b-0 last:pb-0">
                          <div className="flex items-center justify-between gap-2 text-[13px]">
                            <span className="font-medium text-foreground">{entry.displayName}</span>
                            {entry.quota.plan && (
                              <span className="rounded-pill bg-muted px-2 py-0.5 text-[12px] text-muted-foreground">{entry.quota.plan}</span>
                            )}
                          </div>
                          <div className="text-[13px]">
                            <QuotaMeter quota={entry.quota} />
                          </div>
                          {resetAt !== null && <span className="text-[12px] text-muted-foreground">Resets {formatResetTime(resetAt)}</span>}
                        </div>
                      )
                    })}
                  </div>
                )}
              </Card>
            </div>

            {/* Per-ticket breakdown table */}
            <Card as="section" aria-label="Usage by ticket" className="flex flex-col gap-3 p-4">
              <h2 className="m-0 text-[13px] font-semibold text-muted-foreground">
                By ticket, {data.days === 1 ? '1 day' : `${data.days} days`}
              </h2>

              {data.byTicket.length === 0 ? (
                <p className="m-0 text-[13px] text-muted-foreground">No ticket usage recorded in the last {data.days} days.</p>
              ) : (
                <div className="overflow-x-auto">
                  <table className="w-full border-collapse text-[13px]">
                    <thead>
                      <tr>
                        <th className="border-b border-border px-2 py-1.5 text-left text-[12px] font-semibold text-muted-foreground">Ticket</th>
                        <th className="border-b border-border px-2 py-1.5 text-left text-[12px] font-semibold text-muted-foreground">Agent</th>
                        <th className="border-b border-border px-2 py-1.5 text-right font-mono text-[12px] font-semibold text-muted-foreground">Turns</th>
                        <th className="border-b border-border px-2 py-1.5 text-right font-mono text-[12px] font-semibold text-muted-foreground">Input</th>
                        <th className="border-b border-border px-2 py-1.5 text-right font-mono text-[12px] font-semibold text-muted-foreground">Output</th>
                        <th className="border-b border-border px-2 py-1.5 text-right font-mono text-[12px] font-semibold text-muted-foreground">Cost</th>
                      </tr>
                    </thead>
                    <tbody>
                      {data.byTicket.map((row) => {
                        const rowKey = `${row.ticketId}:${row.provider}:${row.model}`

                        return (
                          <tr key={rowKey}>
                            <td className="border-b border-border px-2 py-2 font-mono text-[12.5px] text-foreground">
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
                            <td className="border-b border-border px-2 py-2 text-foreground">{formatAgentLabel(row.provider, row.model)}</td>
                            <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">{row.turns}</td>
                            <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                              {formatCompactTokens(row.inputTokens)}
                            </td>
                            <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                              {formatCompactTokens(row.outputTokens)}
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
            </Card>
          </>
        )}
      </div>
    </div>
  )
}
