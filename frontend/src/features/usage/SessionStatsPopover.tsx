import { useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  Bot,
  ChevronDown,
  ChevronRight,
  Loader2,
  PauseCircle,
  Radio,
  Terminal,
} from 'lucide-react'
import type { AgentTokenUsage } from '../agents/agentApi'
import type { ProviderKind } from '../providers/providerApi'
import {
  formatCompactTokens,
  formatDurationMs,
  formatPercent,
  formatSpeed,
  formatUsd,
  getSessionStats,
  getTicketStats,
  type CostSource,
  type SessionStatsDto,
  type StreamMode,
} from './usageApi'
import { deriveFallbackSessionStats } from './usageDerive'
import { ContextRingIcon, ThroughputCacheSparkline } from './UsageCharts'

export interface SessionStatsTriggerProps {
  ticketId?: string | null
  sessionId?: string | null
  fallbackTokenUsage?: AgentTokenUsage | null
  fallbackModel?: string | null
  fallbackProvider?: ProviderKind | null
  contextPercent?: number | null
  compact?: boolean
  compactNext?: boolean
  onCompact?: () => void
  align?: 'left' | 'right'
  placement?: 'top' | 'bottom'
  defaultExpandedMore?: boolean
  className?: string
}

const EMPTY_STATS: SessionStatsDto = {
  turns: 0,
  steps: 0,
  actualModel: null,
  provider: null,
  inputTokens: 0,
  outputTokens: 0,
  cacheReadTokens: 0,
  cacheCreationTokens: 0,
  totalTokens: 0,
  contextUsedTokens: null,
  contextWindow: null,
  apiEquivalentUsd: null,
  costSource: 'none',
  avgSpeedTokPerSec: null,
  peakSpeedTokPerSec: null,
  latestSpeedTokPerSec: null,
  latestOutputTokens: null,
  latestTtftMs: null,
  cacheHitPercent: null,
  modelTimeMs: null,
  toolTimeMs: null,
  firstTokenLatencyMs: null,
  recentTurns: [],
  subagentCount: 0,
  subagentTokens: 0,
  combinedTotalTokens: 0,
  requestCount: 0,
  toolCallCount: 0,
  subagentCacheHitPercent: null,
  subagentEstCostUsd: null,
  combinedEstCostUsd: null,
  streamMode: 'idle',
}

function costSourceTooltip(source: CostSource): string {
  if (source === 'reported') {
    return 'CLI-reported cost'
  }

  if (source === 'estimated') {
    return 'Estimated API equivalent'
  }

  if (source === 'mixed') {
    return 'Combined CLI-reported and estimated API equivalent'
  }

  return 'API pricing unavailable for this model'
}

function costSourceSuffix(source: CostSource): string | null {
  if (source === 'estimated') {
    return 'est.'
  }

  if (source === 'reported') {
    return 'reported'
  }

  if (source === 'mixed') {
    return 'mixed'
  }

  return null
}

function streamModeMeta(mode: StreamMode): { label: string; Icon: typeof Radio } {
  if (mode === 'stream') {
    return { label: 'Stream', Icon: Radio }
  }

  if (mode === 'terminal') {
    return { label: 'Terminal', Icon: Terminal }
  }

  return { label: 'Idle', Icon: PauseCircle }
}

function computeRecentAvgSpeed(stats: SessionStatsDto): number | null {
  const recentTurns = Array.isArray(stats.recentTurns) ? stats.recentTurns : []
  const speeds = recentTurns
    .map((t) => t.speedTokPerSec)
    .filter((v): v is number => v !== null && Number.isFinite(v) && v >= 0)

  if (speeds.length === 0) {
    return stats.avgSpeedTokPerSec
  }

  const sum = speeds.reduce((acc, value) => acc + value, 0)
  return sum / speeds.length
}

function tokenBreakdownTitle(stats: SessionStatsDto): string | undefined {
  if (stats.totalTokens <= 0) {
    return undefined
  }

  const parts = [`Total: ${Math.round(stats.totalTokens).toLocaleString()}`]

  if (stats.inputTokens > 0) {
    parts.push(`Input: ${Math.round(stats.inputTokens).toLocaleString()}`)
  }

  if (stats.outputTokens > 0) {
    parts.push(`Output: ${Math.round(stats.outputTokens).toLocaleString()}`)
  }

  if (stats.cacheReadTokens > 0) {
    parts.push(`Cache read: ${Math.round(stats.cacheReadTokens).toLocaleString()}`)
  }

  if (stats.cacheCreationTokens > 0) {
    parts.push(`Cache write: ${Math.round(stats.cacheCreationTokens).toLocaleString()}`)
  }

  return parts.join(' · ')
}

export interface SessionStatsPopoverContentProps {
  stats: SessionStatsDto
  loading?: boolean
  defaultExpandedMore?: boolean
}

export function SessionStatsPopoverContent({
  stats,
  loading = false,
  defaultExpandedMore = false,
}: SessionStatsPopoverContentProps) {
  const [showMore, setShowMore] = useState(defaultExpandedMore)

  const recentTurns = Array.isArray(stats.recentTurns) ? stats.recentTurns : []
  const recentAvgSpeed = useMemo(() => computeRecentAvgSpeed(stats), [stats])
  const recentCount = recentTurns.length
  const { label: modeLabel, Icon: ModeIcon } = streamModeMeta(stats.streamMode)
  const costHint = stats.apiEquivalentUsd !== null ? costSourceSuffix(stats.costSource) : null
  const hasTurnsOrSteps = stats.turns > 0 || stats.steps > 0
  const hasSubagentsOrSteps =
    stats.subagentCount > 0 ||
    stats.subagentTokens > 0 ||
    stats.toolCallCount > 0 ||
    stats.requestCount > 0

  return (
    <div className="flex flex-col gap-3 text-ui text-foreground">
      <div className="flex items-center justify-between gap-2">
        <h2 className="m-0 text-meta font-medium text-muted-foreground">Session statistics</h2>
        {loading && (
          <span className="inline-flex items-center gap-1 text-meta text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-3 animate-spin" />
            <span>Updating</span>
          </span>
        )}
      </div>

      <dl className="m-0 flex flex-col gap-2">
        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Turns / steps</dt>
          <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
            {hasTurnsOrSteps ? `${stats.turns} / ${stats.steps}` : '—'}
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Actual model</dt>
          <dd
            title={stats.actualModel ?? undefined}
            className={`m-0 max-w-[180px] truncate font-mono text-code font-medium ${
              stats.actualModel ? 'text-warning' : 'text-muted-foreground'
            }`}
          >
            {stats.actualModel ?? '—'}
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Total tokens</dt>
          <dd
            title={tokenBreakdownTitle(stats)}
            className="m-0 font-mono text-code font-semibold tabular-nums text-foreground"
          >
            {stats.totalTokens > 0 ? formatCompactTokens(stats.totalTokens) : '—'}
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">API equivalent</dt>
          <dd
            title={costSourceTooltip(stats.costSource)}
            className="m-0 inline-flex items-baseline gap-1.5 font-mono text-code font-semibold tabular-nums text-foreground"
          >
            {costHint && <span className="font-sans text-meta font-normal text-muted-foreground">{costHint}</span>}
            <span>{formatUsd(stats.apiEquivalentUsd)}</span>
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Average speed</dt>
          <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
            {formatSpeed(stats.avgSpeedTokPerSec)}
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Peak request speed</dt>
          <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
            {formatSpeed(stats.peakSpeedTokPerSec)}
          </dd>
        </div>

        <div className="flex items-center justify-between gap-3">
          <dt className="text-muted-foreground">Latest speed</dt>
          <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
            {formatSpeed(stats.latestSpeedTokPerSec)}
          </dd>
        </div>
      </dl>

      {/* Embedded mini dual-series sparkline card */}
      <div className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
        <div className="flex flex-wrap items-baseline justify-between gap-x-2 gap-y-0.5 text-meta">
          <span className="shrink-0 whitespace-nowrap font-medium text-muted-foreground">Throughput &amp; cache</span>
          <span className="whitespace-nowrap font-sans tabular-nums text-muted-foreground">
            {recentCount > 0 && recentAvgSpeed !== null
              ? `Last ${recentCount} avg ${formatSpeed(recentAvgSpeed)}`
              : recentCount > 0
                ? `Last ${recentCount} turns`
                : 'No turn history'}
          </span>
        </div>

        <ThroughputCacheSparkline turns={recentTurns} />

        <div className="flex items-center justify-between gap-2 text-meta text-muted-foreground">
          <span className="inline-flex items-center gap-1.5">
            <span aria-hidden="true" className="inline-block h-[2px] w-2.5 rounded-full bg-primary" />
            <span>Speed (tok/s)</span>
          </span>
          <span className="inline-flex items-center gap-1.5">
            <span aria-hidden="true" className="inline-block h-[2px] w-2.5 rounded-full bg-success" />
            <span>Cache hit rate (%)</span>
          </span>
        </div>

        <div className="flex items-center justify-between gap-2 border-t border-border pt-2 text-meta text-muted-foreground">
          <span className="truncate font-mono tabular-nums">
            Output {stats.latestOutputTokens !== null ? formatCompactTokens(stats.latestOutputTokens) : '—'} · TTFT{' '}
            {formatDurationMs(stats.latestTtftMs)}
          </span>
          <span className="inline-flex shrink-0 items-center gap-1 rounded-[6px] border border-border bg-muted px-2 py-0.5 font-sans text-meta font-medium text-foreground">
            <ModeIcon aria-hidden="true" className="size-3 text-muted-foreground" />
            <span>{modeLabel}</span>
          </span>
        </div>
      </div>

      <div className="flex items-center justify-between gap-3">
        <span className="text-muted-foreground">Cache hit</span>
        <span className="font-mono text-code font-semibold tabular-nums text-foreground">
          {formatPercent(stats.cacheHitPercent)}
        </span>
      </div>

      <div>
        <button
          type="button"
          aria-expanded={showMore}
          onClick={() => setShowMore((prev) => !prev)}
          className="inline-flex w-full cursor-pointer items-center gap-1 rounded-[6px] py-0.5 text-left text-ui font-semibold text-foreground transition-colors duration-150 hover:text-primary"
        >
          <span>More statistics</span>
          {showMore ? (
            <ChevronDown aria-hidden="true" className="size-3.5 text-muted-foreground" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5 text-muted-foreground" />
          )}
        </button>

        {showMore && (
          <dl className="m-0 mt-2.5 flex flex-col gap-2 border-t border-border pt-2.5">
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Model time</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatDurationMs(stats.modelTimeMs)}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Tool time</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatDurationMs(stats.toolTimeMs)}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">First token latency</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatDurationMs(stats.firstTokenLatencyMs)}
              </dd>
            </div>
          </dl>
        )}
      </div>

      {hasSubagentsOrSteps && (
        <div className="flex flex-col gap-2 border-t border-border pt-3">
          <div className="flex items-center gap-1.5 text-ui font-medium text-muted-foreground">
            <Bot aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Subagents / Workflow steps</span>
            {stats.subagentCount > 0 && (
              <span className="rounded-pill bg-muted px-2 py-0.5 font-mono text-code tabular-nums text-foreground">
                {stats.subagentCount}
              </span>
            )}
          </div>

          <dl className="m-0 flex flex-col gap-2">
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Subagent / step tokens</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {stats.subagentTokens > 0 ? formatCompactTokens(stats.subagentTokens) : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Combined total</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {stats.combinedTotalTokens > 0 ? formatCompactTokens(stats.combinedTotalTokens) : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Requests / tools</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {`${stats.requestCount} / ${stats.toolCallCount}`}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Subagent cache</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatPercent(stats.subagentCacheHitPercent)}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Subagent est. cost</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatUsd(stats.subagentEstCostUsd)}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Combined est. cost</dt>
              <dd className="m-0 font-mono text-code font-semibold tabular-nums text-foreground">
                {formatUsd(stats.combinedEstCostUsd)}
              </dd>
            </div>
          </dl>
        </div>
      )}
    </div>
  )
}

export function SessionStatsTrigger({
  ticketId = null,
  sessionId = null,
  fallbackTokenUsage = null,
  fallbackModel = null,
  fallbackProvider = null,
  contextPercent = null,
  compact = false,
  compactNext = false,
  onCompact,
  align = 'right',
  placement = 'top',
  defaultExpandedMore = false,
  className,
}: SessionStatsTriggerProps) {
  const [open, setOpen] = useState(false)
  const [fetchNonce, setFetchNonce] = useState(0)
  const [fetched, setFetched] = useState<{ key: string | null; stats: SessionStatsDto | null }>({
    key: null,
    stats: null,
  })

  const rootRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  const targetKey = sessionId ? `session:${sessionId}` : ticketId ? `ticket:${ticketId}` : null
  const activeRequestKey = open && targetKey ? `${targetKey}:${fetchNonce}` : null
  const loading = activeRequestKey !== null && fetched.key !== activeRequestKey

  const fallbackStats = useMemo(
    () => deriveFallbackSessionStats(fallbackTokenUsage, fallbackModel, fallbackProvider),
    [fallbackTokenUsage, fallbackModel, fallbackProvider],
  )

  const effectiveStats = useMemo(() => {
    if (fetched.stats && targetKey && fetched.key?.startsWith(`${targetKey}:`)) {
      return fetched.stats
    }

    return fallbackStats ?? EMPTY_STATS
  }, [fetched, targetKey, fallbackStats])

  useEffect(() => {
    if (!open || !targetKey || !activeRequestKey) {
      return undefined
    }

    const controller = new AbortController()
    let active = true
    const request = sessionId
      ? getSessionStats(sessionId, controller.signal)
      : ticketId
        ? getTicketStats(ticketId, controller.signal)
        : null

    if (!request) {
      return undefined
    }

    request
      .then((res) => {
        if (!active) {
          return
        }

        const normalized: SessionStatsDto | null =
          res && typeof res === 'object' && typeof res.totalTokens === 'number'
            ? {
                ...EMPTY_STATS,
                ...res,
                recentTurns: Array.isArray(res.recentTurns) ? res.recentTurns : [],
              }
            : null

        setFetched({ key: activeRequestKey, stats: normalized })
      })
      .catch(() => {
        if (!active || controller.signal.aborted) {
          return
        }

        setFetched((prev) => ({ key: activeRequestKey, stats: prev.stats }))
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [open, targetKey, activeRequestKey, sessionId, ticketId])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: globalThis.MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open])

  const resolvedContextPercent = useMemo(() => {
    if (
      effectiveStats.contextUsedTokens !== null &&
      effectiveStats.contextWindow !== null &&
      effectiveStats.contextWindow > 0
    ) {
      return Math.max(0, Math.min(100, (effectiveStats.contextUsedTokens / effectiveStats.contextWindow) * 100))
    }

    return contextPercent !== null && Number.isFinite(contextPercent) ? Math.max(0, Math.min(100, contextPercent)) : null
  }, [contextPercent, effectiveStats])

  const hasTokens = effectiveStats.totalTokens > 0
  const secondaryPct =
    effectiveStats.cacheHitPercent !== null
      ? Math.round(effectiveStats.cacheHitPercent)
      : resolvedContextPercent !== null
        ? Math.round(resolvedContextPercent)
        : null

  const triggerAriaLabel = hasTokens
    ? `Session statistics: ${formatCompactTokens(effectiveStats.totalTokens)} tokens${
        secondaryPct !== null ? `, ${secondaryPct}%` : ''
      }`
    : 'Session statistics'

  const toggleOpen = () => {
    setOpen((prev) => {
      const next = !prev

      if (next) {
        setFetchNonce((n) => n + 1)
      }

      return next
    })
  }

  const positionClass = [
    'absolute z-50 max-h-[min(560px,calc(100vh-180px))] w-[348px] max-w-[calc(100vw-32px)] overflow-y-auto rounded-[16px] border border-border bg-card p-4 shadow-card-drag',
    placement === 'top' ? 'bottom-full mb-2' : 'top-full mt-2',
    align === 'right' ? 'right-0' : 'left-0',
  ].join(' ')

  return (
    <div ref={rootRef} className={`relative inline-flex ${className ?? ''}`}>
      <button
        ref={triggerRef}
        type="button"
        data-testid="session-stats-trigger"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={triggerAriaLabel}
        title="Inspect session statistics"
        onClick={toggleOpen}
        className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-surface font-mono text-code tabular-nums text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground ${
          compact ? 'h-[22px] px-2' : 'h-7 px-2.5'
        }`}
      >
        {resolvedContextPercent !== null ? (
          <ContextRingIcon percent={resolvedContextPercent} />
        ) : (
          <Activity aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
        )}

        {compactNext && <span>Compact next</span>}
        {hasTokens ? (
          <span>
            {formatCompactTokens(effectiveStats.totalTokens)}
            {!compact && secondaryPct !== null ? ` · ${secondaryPct}%` : ''}
          </span>
        ) : (
          <span className="font-sans font-medium">Stats</span>
        )}
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Session statistics"
          data-testid="session-stats-popover"
          className={positionClass}
        >
          <section aria-label="Context window" className="mb-3 flex flex-col gap-2 border-b border-border pb-3 text-ui">
            <div className="flex justify-between font-medium">
              <span>Context window</span>
              <span>{resolvedContextPercent === null ? 'Unavailable' : Math.round(resolvedContextPercent) + '% used'}</span>
            </div>
            {resolvedContextPercent !== null && (
              <progress aria-label="Context used" className="h-2 w-full accent-primary" value={resolvedContextPercent} max={100} />
            )}
            {effectiveStats.contextWindow && effectiveStats.contextUsedTokens !== null ? (
              <span className="font-mono text-code">
                {formatCompactTokens(effectiveStats.contextUsedTokens)} of {formatCompactTokens(effectiveStats.contextWindow)} ·{' '}
                {formatCompactTokens(Math.max(0, effectiveStats.contextWindow - effectiveStats.contextUsedTokens))} free
              </span>
            ) : null}
            {effectiveStats.contextBreakdown && (
              <dl className="grid grid-cols-2 gap-1 text-meta">
                <dt>New input</dt><dd className="text-right font-mono">{formatCompactTokens(effectiveStats.contextBreakdown.input)}</dd>
                <dt>Cached input</dt><dd className="text-right font-mono">{formatCompactTokens(effectiveStats.contextBreakdown.cached)}</dd>
                <dt>Output</dt><dd className="text-right font-mono">{formatCompactTokens(effectiveStats.contextBreakdown.output)}</dd>
              </dl>
            )}
            <div className="text-meta text-muted-foreground">Session totals · Input {formatCompactTokens(effectiveStats.inputTokens)} · Output {formatCompactTokens(effectiveStats.outputTokens)} · Cached {formatCompactTokens(effectiveStats.cacheReadTokens)}</div>
            {onCompact && (
              <>
                <button type="button" aria-pressed={compactNext} className="rounded-input border border-border px-2 py-1 text-primary hover:bg-muted" onClick={onCompact}>
                  {compactNext ? 'Cancel compaction' : 'Compact on next message'}
                </button>
                <p className="text-meta text-muted-foreground">Start a fresh session with a short local summary. Chat history stays available.</p>
              </>
            )}
          </section>
          <SessionStatsPopoverContent
            stats={effectiveStats}
            loading={loading}
            defaultExpandedMore={defaultExpandedMore}
          />
        </div>
      )}
    </div>
  )
}
