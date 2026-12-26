import { useEffect, useId, useMemo, useRef, useState, type PointerEvent, type ReactNode } from 'react'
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
import { apiErrorMessage } from '../../lib/api'
import { OptionPicker, PICKER_BUTTON_CLASS } from '../../shared/ui/OptionPicker'
import type { AgentTokenUsage } from '../agents/agentApi'
import type { ProviderKind } from '../providers/providerApi'
import { autoCompactOptions, contextLimit, formatContextTokens, loadAutoCompact, saveAutoCompact, useAutoCompact } from './autoCompactApi'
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
import { ChartTip, ContextRingIcon, ThroughputCacheSparkline } from './UsageCharts'

export interface SessionStatsTriggerProps {
  ticketId?: string | null
  sessionId?: string | null
  fallbackTokenUsage?: AgentTokenUsage | null
  fallbackModel?: string | null
  fallbackProvider?: ProviderKind | null
  contextPercent?: number | null
  compact?: boolean
  /** Shows "Auto-compact at" and measures against it. Off for terminals, which it does not control. */
  autoCompact?: boolean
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

/** Share of the limit in use, 0-100. A percentage from elsewhere is measured against the model's window, so it is converted. */
function contextUsedPercent(stats: SessionStatsDto, windowPercent: number | null, threshold: number | null): number | null {
  const limit = contextLimit(stats.contextWindow, threshold)
  let percent: number | null = null

  if (stats.contextUsedTokens !== null) {
    percent = limit === null ? null : (stats.contextUsedTokens / limit) * 100
  } else if (windowPercent !== null && Number.isFinite(windowPercent)) {
    percent = stats.contextWindow !== null && limit !== null ? (windowPercent * stats.contextWindow) / limit : windowPercent
  }

  return percent === null ? null : Math.max(0, Math.min(100, percent))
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

function StatRow({ label, value, title }: { label: string; value: ReactNode; title?: string }) {
  return (
    <div className="flex items-center justify-between gap-3">
      <dt className="shrink-0 text-muted-foreground">{label}</dt>
      <dd title={title} className="m-0 min-w-0 truncate font-mono text-code tabular-nums text-foreground">
        {value}
      </dd>
    </div>
  )
}

/** The numbers behind "More statistics". A value the CLI did not report has no row. */
function MoreStatistics({ stats }: { stats: SessionStatsDto }) {
  const recentTurns = Array.isArray(stats.recentTurns) ? stats.recentTurns : []
  const recentAvgSpeed = computeRecentAvgSpeed(stats)
  const { label: modeLabel, Icon: ModeIcon } = streamModeMeta(stats.streamMode)
  const costHint = costSourceSuffix(stats.costSource)
  const hasTurns = stats.turns > 0 || stats.steps > 0
  const hasSubagents = stats.subagentCount > 0 || stats.subagentTokens > 0
  const speed = (value: number | null) => (value === null ? null : formatSpeed(value))
  const duration = (value: number | null) => (value === null ? null : formatDurationMs(value))
  const rows: Array<{ label: string; value: ReactNode; title?: string }> = [
    { label: 'Actual model', value: stats.actualModel, title: stats.actualModel ?? undefined },
    { label: 'Turns / steps', value: hasTurns ? `${stats.turns} / ${stats.steps}` : null },
    { label: 'Requests / tools', value: stats.requestCount > 0 ? `${stats.requestCount} / ${stats.toolCallCount}` : null },
    {
      label: 'Total tokens',
      value: stats.totalTokens > 0 ? formatCompactTokens(stats.totalTokens) : null,
      title: tokenBreakdownTitle(stats),
    },
    { label: 'Cache hit', value: stats.cacheHitPercent === null ? null : formatPercent(stats.cacheHitPercent) },
    {
      label: 'API equivalent',
      value:
        stats.apiEquivalentUsd === null ? null : (
          <>
            {costHint && <span className="mr-1.5 font-sans text-meta text-muted-foreground">{costHint}</span>}
            <span>{formatUsd(stats.apiEquivalentUsd)}</span>
          </>
        ),
      title: costSourceTooltip(stats.costSource),
    },
    { label: 'Average speed', value: speed(stats.avgSpeedTokPerSec) },
    { label: 'Peak request speed', value: speed(stats.peakSpeedTokPerSec) },
    { label: 'Latest speed', value: speed(stats.latestSpeedTokPerSec) },
    { label: 'Latest output', value: stats.latestOutputTokens === null ? null : formatCompactTokens(stats.latestOutputTokens) },
    { label: 'Latest first token', value: duration(stats.latestTtftMs) },
    { label: 'First token latency', value: duration(stats.firstTokenLatencyMs) },
    { label: 'Model time', value: duration(stats.modelTimeMs) },
    { label: 'Tool time', value: duration(stats.toolTimeMs) },
  ]
  const subagentRows: typeof rows = [
    { label: 'Subagent / step tokens', value: stats.subagentTokens > 0 ? formatCompactTokens(stats.subagentTokens) : null },
    { label: 'Combined total', value: stats.combinedTotalTokens > 0 ? formatCompactTokens(stats.combinedTotalTokens) : null },
    { label: 'Subagent cache', value: stats.subagentCacheHitPercent === null ? null : formatPercent(stats.subagentCacheHitPercent) },
    { label: 'Subagent est. cost', value: stats.subagentEstCostUsd === null ? null : formatUsd(stats.subagentEstCostUsd) },
    { label: 'Combined est. cost', value: stats.combinedEstCostUsd === null ? null : formatUsd(stats.combinedEstCostUsd) },
  ]
  const render = (list: typeof rows) =>
    list.filter((row) => row.value !== null).map((row) => <StatRow key={row.label} {...row} />)

  return (
    <div className="mt-2.5 flex flex-col gap-3 border-t border-border pt-2.5">
      <dl className="m-0 flex flex-col gap-1.5">
        {render(rows)}
        <StatRow
          label="Source"
          value={
            <span className="inline-flex items-center gap-1 font-sans text-meta">
              <ModeIcon aria-hidden="true" className="size-3 text-muted-foreground" />
              <span>{modeLabel}</span>
            </span>
          }
        />
      </dl>

      {recentTurns.length > 0 && (
        <div className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
          <div className="flex flex-wrap items-baseline justify-between gap-x-2 gap-y-0.5 text-meta">
            <span className="shrink-0 whitespace-nowrap font-medium text-muted-foreground">Throughput &amp; cache</span>
            <span className="whitespace-nowrap font-sans tabular-nums text-muted-foreground">
              {recentAvgSpeed !== null
                ? `Last ${recentTurns.length} avg ${formatSpeed(recentAvgSpeed)}`
                : `Last ${recentTurns.length} turns`}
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
        </div>
      )}

      {hasSubagents && (
        <div className="flex flex-col gap-1.5">
          <div className="flex items-center gap-1.5 font-medium text-muted-foreground">
            <Bot aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Subagents / Workflow steps</span>
            {stats.subagentCount > 0 && (
              <span className="rounded-pill bg-muted px-2 py-0.5 font-mono text-code tabular-nums text-foreground">
                {stats.subagentCount}
              </span>
            )}
          </div>
          <dl className="m-0 flex flex-col gap-1.5">{render(subagentRows)}</dl>
        </div>
      )}
    </div>
  )
}

interface ContextPart {
  label: string
  /** Not known when the CLI reports only a percentage. */
  tokens: number | null
  /** Share of the limit, 0-100. */
  share: number | null
  className: string
}

const FREE_SPACE = 'Free space'

/** Width and right edge of every part, in percent. Free space takes the rest. */
function layOutContext(parts: readonly ContextPart[], percent: number) {
  const segments: Array<{ part: ContextPart; width: number; end: number }> = []
  const filled = parts.filter((part) => part.label !== FREE_SPACE)
  const used = filled.reduce((sum, part) => sum + (part.tokens ?? 1), 0)
  let end = 0

  for (const part of parts) {
    const width = part.label === FREE_SPACE ? 100 - end : ((part.tokens ?? 1) / used) * Math.min(100, percent)
    end += width
    segments.push({ part, width, end })
  }

  return segments
}

/**
 * Bar in the colors of the rows below it. Pointing at a part shows its numbers and marks its row, and the other way round.
 * Widths are set from script because the CSP forbids style attributes (D12).
 */
function ContextBar({ percent, parts, active, onActive }: {
  percent: number
  parts: readonly ContextPart[]
  active: string | null
  onActive: (label: string | null) => void
}) {
  const segments = layOutContext(parts, percent)
  const shown = segments.find((segment) => segment.part.label === active) ?? null
  const onPointerMove = (event: PointerEvent<HTMLElement>) => {
    const box = event.currentTarget.getBoundingClientRect()
    const x = box.width > 0 ? ((event.clientX - box.left) / box.width) * 100 : 0
    onActive(segments.find((segment) => x <= segment.end)?.part.label ?? null)
  }

  return (
    <div className="relative -my-1.5 py-1.5" data-testid="context-bar" onPointerMove={onPointerMove} onPointerLeave={() => onActive(null)}>
      <div
        role="progressbar"
        aria-label="Context used"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.min(100, Math.round(percent))}
        className="flex h-2 w-full overflow-hidden rounded-full bg-muted"
      >
        {segments.map(({ part, width }) => (
          <span
            key={part.label}
            aria-hidden="true"
            ref={(el) => {
              if (el) {
                el.style.width = `${width.toFixed(2)}%`
              }
            }}
            className={`block h-full transition-opacity duration-150 ${part.label === FREE_SPACE ? 'bg-muted' : part.className} ${
              shown && shown.part !== part ? 'opacity-40' : ''
            }`}
          />
        ))}
      </div>
      {shown && (
        <ChartTip xPercent={shown.end - shown.width / 2} topPx={4}>
          <span className="flex items-center gap-1.5">
            <span aria-hidden="true" className={`size-2 rounded-full ${shown.part.className}`} />
            <span>{shown.part.label}</span>
            <span className="font-mono text-code font-semibold tabular-nums text-foreground">
              {shown.part.tokens === null ? formatPercent(percent) : formatContextTokens(shown.part.tokens)}
            </span>
            {shown.part.tokens !== null && shown.part.share !== null && (
              <span className="font-mono text-code tabular-nums">{formatPercent(shown.part.share)}</span>
            )}
          </span>
        </ChartTip>
      )}
    </div>
  )
}

function AutoCompactSelect({ contextWindow, usedTokens }: { contextWindow: number | null; usedTokens: number | null }) {
  const saved = useAutoCompact()
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const id = useId()

  const change = async (value: string) => {
    setSaving(true)
    setError(null)

    try {
      await saveAutoCompact(value === '' ? null : Number(value))
    } catch (cause: unknown) {
      setError(apiErrorMessage(cause, 'Could not save the setting.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <div className="flex flex-col gap-1">
      <div className="flex items-center justify-between gap-3">
        <span>Auto-compact at</span>
        <OptionPicker
          id={id}
          name="Auto-compact at"
          floating
          describedBy={`${id}-hint`}
          busy={saving}
          value={saved === null ? '' : String(saved)}
          onChoose={(value) => void change(value)}
          className={`${PICKER_BUTTON_CLASS} min-w-[92px]`}
          options={[
            { id: '', label: 'Default', hint: 'the CLI decides' },
            ...autoCompactOptions(contextWindow, saved).map((size) => ({
              id: String(size),
              label: formatContextTokens(size),
              hint: usedTokens !== null && usedTokens >= size ? 'compacts on the next message' : undefined,
            })),
          ]}
        />
      </div>
      <p id={`${id}-hint`} className="m-0 text-meta text-muted-foreground">
        A lower value uses less of your limits. Older messages are summarized sooner.
      </p>
      {error && (
        <p role="alert" className="m-0 text-meta text-danger">
          {error}
        </p>
      )}
    </div>
  )
}

export interface SessionStatsPopoverContentProps {
  stats: SessionStatsDto
  /** Used when the size in tokens is not known. */
  contextPercent?: number | null
  /** Off for terminals: their CLI compacts on its own settings. */
  autoCompact?: boolean
  loading?: boolean
  compactNext?: boolean
  onCompact?: () => void
  defaultExpandedMore?: boolean
}

export function SessionStatsPopoverContent({
  stats,
  contextPercent = null,
  autoCompact = true,
  loading = false,
  compactNext = false,
  onCompact,
  defaultExpandedMore = false,
}: SessionStatsPopoverContentProps) {
  const [showMore, setShowMore] = useState(defaultExpandedMore)
  const moreId = useId()
  const saved = useAutoCompact()
  const used = stats.contextUsedTokens
  const limit = contextLimit(stats.contextWindow, autoCompact ? saved : null)
  const percent = contextUsedPercent(stats, contextPercent, autoCompact ? saved : null)
  const [active, setActive] = useState<string | null>(null)
  const breakdown = used !== null ? stats.contextBreakdown : null
  const share = (tokens: number) => (limit === null ? null : (tokens / limit) * 100)
  const parts: ContextPart[] = breakdown
    ? [
        { label: 'Cached input', tokens: breakdown.cached, className: 'bg-primary' },
        { label: 'New input', tokens: breakdown.input, className: 'bg-warning' },
        { label: 'Output', tokens: breakdown.output, className: 'bg-success' },
      ]
        .filter((part) => part.tokens > 0)
        .map((part) => ({ ...part, share: share(part.tokens) }))
    : []
  const free = used !== null && limit !== null ? Math.max(0, limit - used) : null
  const freeRow: ContextPart[] =
    free === null ? [] : [{ label: FREE_SPACE, tokens: free, share: share(free), className: 'border border-field bg-muted' }]
  const rows = [...parts, ...freeRow]
  const bar = parts.length > 0 ? rows : [{ label: 'Used', tokens: used, share: percent, className: 'bg-primary' }, ...freeRow]

  return (
    <div className="flex flex-col gap-3 text-ui text-foreground">
      <section aria-label="Context" className="flex flex-col gap-2">
        <div className="flex items-center justify-between gap-2">
          <h2 className="m-0 text-meta font-medium text-muted-foreground">Context</h2>
          {loading && (
            <span className="inline-flex items-center gap-1 text-meta text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-3 animate-spin" />
              <span>Updating</span>
            </span>
          )}
        </div>

        {percent === null && used === null ? (
          <p className="m-0 text-muted-foreground">The agent has not reported its context size yet.</p>
        ) : (
          <>
            <div className="flex items-baseline justify-between gap-3">
              <span className="font-medium">{percent === null ? 'Used' : `Used ${Math.round(percent)}%`}</span>
              {used !== null && (
                <span className="font-mono text-code tabular-nums text-muted-foreground">
                  {limit === null
                    ? `${formatContextTokens(used)}, limit unknown`
                    : `${formatContextTokens(used)} / ${formatContextTokens(limit)}`}
                </span>
              )}
            </div>
            {percent !== null && <ContextBar percent={percent} parts={bar} active={active} onActive={setActive} />}
          </>
        )}

        {autoCompact && <AutoCompactSelect contextWindow={stats.contextWindow} usedTokens={used} />}

        {rows.length > 0 && (
          <ul aria-label="Context details" className="m-0 flex list-none flex-col gap-1 p-0">
            {rows.map((row) => (
              <li
                key={row.label}
                onPointerEnter={() => setActive(row.label)}
                onPointerLeave={() => setActive(null)}
                className={`-mx-1.5 flex items-center gap-2 rounded-control px-1.5 ${active === row.label ? 'bg-muted' : ''}`}
              >
                <span aria-hidden="true" className={`size-2 shrink-0 rounded-full ${row.className}`} />
                <span className="flex-1">{row.label}</span>
                <span className="font-mono text-code tabular-nums">{formatContextTokens(row.tokens ?? 0)}</span>
                <span className="w-[52px] text-right font-mono text-code tabular-nums text-muted-foreground">
                  {row.share === null ? '' : formatPercent(row.share)}
                </span>
              </li>
            ))}
          </ul>
        )}

        {onCompact && (
          <button
            type="button"
            aria-pressed={compactNext}
            title="Starts a fresh session with a short local summary. Chat history stays available."
            className="cursor-pointer self-start rounded-control border border-border px-2 py-1 text-primary hover:bg-muted"
            onClick={onCompact}
          >
            {compactNext ? 'Cancel compaction' : 'Compact on next message'}
          </button>
        )}
      </section>

      <div className="border-t border-border pt-2">
        <button
          type="button"
          aria-expanded={showMore}
          aria-controls={showMore ? moreId : undefined}
          onClick={() => setShowMore((prev) => !prev)}
          className="inline-flex w-full cursor-pointer items-center gap-1 rounded-control py-0.5 text-left font-medium text-muted-foreground transition-colors duration-150 hover:text-foreground"
        >
          <span>More statistics</span>
          {showMore ? (
            <ChevronDown aria-hidden="true" className="size-3.5" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5" />
          )}
        </button>
        {showMore && (
          <div id={moreId}>
            <MoreStatistics stats={stats} />
          </div>
        )}
      </div>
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
  autoCompact = true,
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
    if (open && autoCompact) {
      loadAutoCompact().catch(() => undefined)
    }
  }, [open, autoCompact])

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

  const savedAutoCompact = useAutoCompact()
  const resolvedContextPercent = contextUsedPercent(effectiveStats, contextPercent, autoCompact ? savedAutoCompact : null)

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

  const contextLimitTokens = contextLimit(effectiveStats.contextWindow, autoCompact ? savedAutoCompact : null)
  const triggerTitle =
    effectiveStats.contextUsedTokens !== null && contextLimitTokens !== null && resolvedContextPercent !== null
      ? `Context: ${formatContextTokens(effectiveStats.contextUsedTokens)} of ${formatContextTokens(contextLimitTokens)} used (${Math.round(resolvedContextPercent)}%)`
      : 'Inspect session statistics'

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
        title={triggerTitle}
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
          <SessionStatsPopoverContent
            stats={effectiveStats}
            contextPercent={contextPercent}
            autoCompact={autoCompact}
            loading={loading}
            compactNext={compactNext}
            onCompact={onCompact}
            defaultExpandedMore={defaultExpandedMore}
          />
        </div>
      )}
    </div>
  )
}
