import { api } from '../../lib/api'
import type { ProviderKind, ProviderQuota } from '../providers/providerApi'

export type UsagePeriod = '24h' | 'weekly' | '7d' | '14d' | '30d'
export type CostSource = 'reported' | 'estimated' | 'mixed' | 'none'
export type TurnStatus = 'ok' | 'error' | 'rate_limited' | 'interrupted'
export type StreamMode = 'stream' | 'terminal' | 'idle'

export interface UsageSummary {
  tokensToday: number
  turnsToday: number
  ticketsToday: number
  tokens7Days: number
  previous7DaysTokens: number
  tokens7DaysDeltaPercent: number | null
  reportedCost7DaysUsd: number
  agentsRunning: number
  agentsWaiting: number
}

export interface DailyUsageRow {
  day: string
  provider: ProviderKind
  model: string
  inputTokens: number
  outputTokens: number
  totalTokens: number
  turns: number
  reportedCostUsd: number | null
}

export interface TicketUsageRow {
  ticketId: string
  ticketKey: string
  ticketTitle: string
  provider: ProviderKind
  model: string
  turns: number
  inputTokens: number
  outputTokens: number
  totalTokens: number
  reportedCostUsd: number | null
}

export interface ProviderQuotaSummary {
  provider: ProviderKind
  displayName: string
  quota: ProviderQuota | null
}

export interface UsageOverview {
  requestCount: number
  successCount: number
  errorCount: number
  requestSparkline: number[]
  totalTokens: number
  inputTokens: number
  outputTokens: number
  cacheReadTokens: number
  cacheCreationTokens: number
  cacheHitPercent: number | null
  tokenSparkline: number[]
  totalCostUsd: number | null
  reportedCostUsd: number | null
  estimatedCostUsd: number | null
  pricedRequests: number
  totalRequests: number
  costSparkline: number[]
  periodStartMs: number
  periodEndMs: number
  periodResetsAtMs: number | null
}

export interface UsageHeatmapBucket {
  bucketStartMs: number
  label: string
  tokens: number
  requests: number
  costUsd: number | null
}

export interface ModelHealthBucket {
  bucketStartMs: number
  okCount: number
  errorCount: number
  rateLimitCount: number
}

export interface ModelHealthRow {
  provider: ProviderKind
  model: string
  successRate: number | null
  buckets: ModelHealthBucket[]
}

export interface ModelUsageRow {
  provider: ProviderKind
  model: string
  requests: number
  successCount: number
  errorCount: number
  inputTokens: number
  outputTokens: number
  cacheReadTokens: number
  totalTokens: number
  sharePercent: number
  costUsd: number | null
  costSharePercent: number | null
}

export interface ProjectUsageRow {
  projectId: string
  projectName: string
  requests: number
  tokens: number
  costUsd: number | null
  ticketCount: number
}

export interface UsageTurnRow {
  id: string
  atMs: number
  provider: ProviderKind
  model: string
  projectId: string | null
  ticketId: string | null
  ticketKey?: string | null
  status: TurnStatus | string
  errorCode: string | null
  inputTokens: number
  outputTokens: number
  cacheHitPercent: number | null
  totalTokens: number
  costUsd: number | null
  durationMs: number | null
  ttftMs: number | null
}

export interface QuotaSnapshotWindow {
  name: string
  usedPercent: number
  resetsAt: number | null
  limited: boolean
  tokensUsed?: number | null
  costUsd?: number | null
  pacePercent?: number | null
}

export interface QuotaSnapshot {
  provider: ProviderKind
  profileId: string | null
  accountLabel: string
  plan: string | null
  observedAtMs: number
  windows: QuotaSnapshotWindow[]
}

/** A share of the period totals. Cost is not rounded, so the parts add up. */
export interface UsageAmount {
  requests: number
  tokens: number
  costUsd?: number | null
  timeMs?: number | null
}

/** A missing step holds chat, terminals and everything else without a step. */
export interface StepUsage {
  step?: string | null
  amount: UsageAmount
}

export interface ReworkUsage {
  firstRuns: UsageAmount
  rework: UsageAmount
  unattributed: UsageAmount
}

export interface TicketStepUsage {
  ticketId?: string | null
  ticketKey?: string | null
  ticketTitle?: string | null
  total: UsageAmount
  steps: StepUsage[]
  rework: ReworkUsage
}

export interface UsageBreakdown {
  steps: StepUsage[]
  rework: ReworkUsage
  tickets: TicketStepUsage[]
}

export interface UsageResponse {
  days: number
  generatedAt: number
  summary: UsageSummary
  daily: DailyUsageRow[]
  byTicket: TicketUsageRow[]
  quotas: ProviderQuotaSummary[]
  overview?: UsageOverview | null
  heatmap?: UsageHeatmapBucket[] | null
  modelHealth?: ModelHealthRow[] | null
  byModel?: ModelUsageRow[] | null
  byProject?: ProjectUsageRow[] | null
  recentRequests?: UsageTurnRow[] | null
  recentErrors?: UsageTurnRow[] | null
  quotaSnapshots?: QuotaSnapshot[] | null
  breakdown?: UsageBreakdown | null
  failures?: UsageFailure[] | null
}

/** Failed turns with the same agent, model and reason. Without a model, they failed before one ran. */
export interface UsageFailure {
  provider: ProviderKind
  model?: string | null
  reason: string
  count: number
  lastAtMs: number
}

export interface SessionTurnPoint {
  atMs: number
  outputTokens: number
  speedTokPerSec: number | null
  cacheHitPercent: number | null
  ttftMs: number | null
}

export interface SessionStatsDto {
  turns: number
  steps: number
  actualModel: string | null
  provider: ProviderKind | null
  inputTokens: number
  outputTokens: number
  cacheReadTokens: number
  cacheCreationTokens: number
  totalTokens: number
  contextBreakdown?: { input: number; cached: number; output: number } | null
  contextUsedTokens: number | null
  /** Context size after the first turn that reported one. */
  contextStartTokens?: number | null
  contextWindow: number | null
  apiEquivalentUsd: number | null
  costSource: CostSource
  avgSpeedTokPerSec: number | null
  peakSpeedTokPerSec: number | null
  latestSpeedTokPerSec: number | null
  latestOutputTokens: number | null
  latestTtftMs: number | null
  cacheHitPercent: number | null
  modelTimeMs: number | null
  toolTimeMs: number | null
  firstTokenLatencyMs: number | null
  recentTurns: SessionTurnPoint[]
  subagentCount: number
  subagentTokens: number
  combinedTotalTokens: number
  requestCount: number
  toolCallCount: number
  subagentCacheHitPercent: number | null
  subagentEstCostUsd: number | null
  combinedEstCostUsd: number | null
  streamMode: StreamMode
}

export interface DailyBarPoint {
  day: string
  label: string
  claudeTokens: number
  codexTokens: number
  geminiTokens: number
  totalTokens: number
  turns: number
}

export interface UsageQueryOptions {
  days?: number
  period?: UsagePeriod
  projectId?: string | null
  provider?: ProviderKind | 'all' | null
  tzOffsetMinutes?: number
  signal?: AbortSignal
}

function usageParams(options: UsageQueryOptions): URLSearchParams {
  const params = new URLSearchParams()

  if (options.days !== undefined) {
    params.set('days', String(options.days))
  }

  if (options.period) {
    params.set('period', options.period)
  }

  if (options.projectId && options.projectId !== 'all') {
    params.set('projectId', options.projectId)
  }

  if (options.provider && options.provider !== 'all') {
    params.set('provider', options.provider)
  }

  if (options.tzOffsetMinutes !== undefined && Number.isFinite(options.tzOffsetMinutes)) {
    params.set('tzOffsetMinutes', String(Math.round(options.tzOffsetMinutes)))
  }

  return params
}

/** The CSV file with every request of the same period and filters. */
export function usageCsvUrl(options: UsageQueryOptions): string {
  return `/api/usage/export.csv?${usageParams(options).toString()}`
}

export function getUsage(days?: number, signal?: AbortSignal): Promise<UsageResponse>
export function getUsage(options: UsageQueryOptions): Promise<UsageResponse>
export function getUsage(
  optionsOrDays: number | UsageQueryOptions = 30,
  signalArg?: AbortSignal,
): Promise<UsageResponse> {
  if (typeof optionsOrDays === 'number') {
    return api<UsageResponse>(`/api/usage?days=${optionsOrDays}`, { signal: signalArg })
  }

  const query = usageParams(optionsOrDays).toString()
  const path = query.length > 0 ? `/api/usage?${query}` : '/api/usage'
  return api<UsageResponse>(path, { signal: optionsOrDays.signal ?? signalArg })
}

export function getUsagePage(start: number, end: number, offset: number, errors: boolean, projectId: string,
  provider: ProviderKind | 'all', signal: AbortSignal): Promise<UsageTurnRow[]> {
  const query = usageParams({ projectId, provider })
  query.set('start', String(start))
  query.set('end', String(end))
  query.set('offset', String(offset))
  query.set('errors', String(errors))
  return api<UsageTurnRow[]>(`/api/usage/turns?${query}`, { signal })
}

export function getTicketStats(ticketId: string, signal?: AbortSignal): Promise<SessionStatsDto> {
  return api<SessionStatsDto>(`/api/tickets/${encodeURIComponent(ticketId)}/stats`, { signal })
}

export function getSessionStats(sessionId: string, signal?: AbortSignal): Promise<SessionStatsDto> {
  return api<SessionStatsDto>(`/api/sessions/${encodeURIComponent(sessionId)}/stats`, { signal })
}

export function refreshProviderQuota(
  providerKind: ProviderKind,
  signal?: AbortSignal,
): Promise<ProviderQuota | ProviderQuotaSummary | null> {
  return api<ProviderQuota | ProviderQuotaSummary | null>(
    `/api/providers/${encodeURIComponent(providerKind)}/quota/refresh`,
    { method: 'POST', signal },
  )
}

export function formatCompactTokens(tokens: number): string {
  const safe = Number.isFinite(tokens) && tokens > 0 ? tokens : 0

  if (safe >= 1_000_000_000) {
    return `${(safe / 1_000_000_000).toFixed(1)}B`
  }

  if (safe >= 1_000_000) {
    return `${(safe / 1_000_000).toFixed(1)}M`
  }

  if (safe >= 10_000) {
    return `${Math.round(safe / 1_000)}k`
  }

  if (safe >= 1_000) {
    return `${(safe / 1_000).toFixed(1)}k`
  }

  return String(Math.round(safe))
}

export function formatUsd(amount: number | null | undefined): string {
  if (amount === null || amount === undefined || !Number.isFinite(amount)) {
    return '—'
  }

  if (amount <= 0) {
    return '$0.00'
  }

  if (amount < 0.005) {
    return '<$0.01'
  }

  return `$${amount.toFixed(2)}`
}

export function formatPercent(value: number | null | undefined, digits = 1): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return '—'
  }

  const clamped = Math.max(0, Math.min(100, value))
  return `${clamped.toFixed(digits)}%`
}

export function formatSpeed(tokPerSec: number | null | undefined): string {
  if (tokPerSec === null || tokPerSec === undefined || !Number.isFinite(tokPerSec) || tokPerSec < 0) {
    return '—'
  }

  return `${tokPerSec.toFixed(1)} tok/s`
}

export function formatDurationMs(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || !Number.isFinite(ms) || ms < 0) {
    return '—'
  }

  if (ms < 1_000) {
    return `${Math.round(ms)}ms`
  }

  const totalSeconds = ms / 1_000

  if (totalSeconds < 60) {
    return `${totalSeconds.toFixed(1)}s`
  }

  const roundedSeconds = Math.round(totalSeconds)
  const hours = Math.floor(roundedSeconds / 3_600)
  const minutes = Math.floor((roundedSeconds % 3_600) / 60)
  const seconds = roundedSeconds % 60

  if (hours > 0) {
    return `${hours}h ${minutes}m ${seconds}s`
  }

  return `${minutes}m ${seconds}s`
}

export function formatShortDateTime(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || !Number.isFinite(ms)) {
    return '—'
  }

  const date = new Date(ms)
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  const hours = String(date.getHours()).padStart(2, '0')
  const minutes = String(date.getMinutes()).padStart(2, '0')
  return `${month}/${day}, ${hours}:${minutes}`
}

/** The time one point of a chart covers: "12/23, 14:00 – 15:00", with a second date when it ends on another day. */
export function formatBucketRange(startMs: number, endMs: number): string {
  const end = formatShortDateTime(endMs)
  const sameDay = new Date(startMs).toDateString() === new Date(endMs).toDateString()
  return `${formatShortDateTime(startMs)} – ${sameDay ? end.slice(end.indexOf(' ') + 1) : end}`
}

export function formatPeriodRange(
  startMs: number,
  endMs: number,
  resetsAtMs: number | null,
  nowMs = Date.now(),
): string {
  const startDate = new Date(startMs)
  const startYear = startDate.getFullYear()
  const startLabel = `${String(startDate.getMonth() + 1).padStart(2, '0')}/${String(startDate.getDate()).padStart(2, '0')}/${startYear}, ${String(startDate.getHours()).padStart(2, '0')}:${String(startDate.getMinutes()).padStart(2, '0')}`
  const isNearNow = Math.abs(nowMs - endMs) < 15 * 60_000
  const endLabel = isNearNow ? 'Now' : formatShortDateTime(endMs)
  const base = `${startLabel} – ${endLabel}`

  if (resetsAtMs !== null && Number.isFinite(resetsAtMs)) {
    return `${base} (resets ${formatShortDateTime(resetsAtMs)})`
  }

  return base
}

export function formatRelativeAgo(ms: number, nowMs = Date.now()): string {
  if (!Number.isFinite(ms)) {
    return '—'
  }

  const diffMs = Math.max(0, nowMs - ms)
  const minutes = Math.floor(diffMs / 60_000)

  if (minutes < 1) {
    return 'just now'
  }

  if (minutes < 60) {
    return `${minutes}m ago`
  }

  const hours = Math.floor(minutes / 60)

  if (hours < 24) {
    return `${hours}h ago`
  }

  const days = Math.floor(hours / 24)
  return `${days}d ago`
}

export function formatResetCountdown(
  resetsAtMs: number | null | undefined,
  nowMs = Date.now(),
): { text: string; likelyReset: boolean } | null {
  if (resetsAtMs === null || resetsAtMs === undefined || !Number.isFinite(resetsAtMs)) {
    return null
  }

  const remainingMs = resetsAtMs - nowMs

  if (remainingMs <= 0) {
    return { text: 'Likely reset', likelyReset: true }
  }

  const totalMinutes = Math.max(1, Math.round(remainingMs / 60_000))
  const days = Math.floor(totalMinutes / (60 * 24))
  const hours = Math.floor((totalMinutes % (60 * 24)) / 60)
  const minutes = totalMinutes % 60

  if (days > 0) {
    if (hours > 0) {
      return { text: `Resets in ${days}d ${hours}h`, likelyReset: false }
    }

    return { text: `Resets in ${days}d`, likelyReset: false }
  }

  if (hours > 0) {
    if (minutes > 0) {
      return { text: `Resets in ${hours}h ${minutes}m`, likelyReset: false }
    }

    return { text: `Resets in ${hours}h`, likelyReset: false }
  }

  return { text: `Resets in ${minutes}m`, likelyReset: false }
}

export function formatProviderName(provider: ProviderKind): string {
  if (provider === 'claudeCode') {
    return 'Claude Code'
  }

  if (provider === 'codex') {
    return 'Codex'
  }

  return 'Gemini CLI'
}

export function formatAgentLabel(provider: ProviderKind, model: string): string {
  const name = formatProviderName(provider)
  const trimmed = model.trim()

  if (trimmed.length === 0) {
    return name
  }

  return `${name} · ${trimmed}`
}

export function buildDailySeries(days: number, generatedAt: number, rows: readonly DailyUsageRow[]): DailyBarPoint[] {
  const count = Math.max(1, Math.min(365, Math.round(days)))
  const endUtc = new Date(generatedAt)
  const endDayUtc = Date.UTC(endUtc.getUTCFullYear(), endUtc.getUTCMonth(), endUtc.getUTCDate())

  const byDay = new Map<string, DailyBarPoint>()
  const points: DailyBarPoint[] = []

  for (let offset = count - 1; offset >= 0; offset -= 1) {
    const d = new Date(endDayUtc - offset * 86_400_000)
    const yyyy = d.getUTCFullYear()
    const mm = String(d.getUTCMonth() + 1).padStart(2, '0')
    const dd = String(d.getUTCDate()).padStart(2, '0')
    const day = `${yyyy}-${mm}-${dd}`
    const point: DailyBarPoint = {
      day,
      label: String(d.getUTCDate()),
      claudeTokens: 0,
      codexTokens: 0,
      geminiTokens: 0,
      totalTokens: 0,
      turns: 0,
    }
    byDay.set(day, point)
    points.push(point)
  }

  for (const row of rows) {
    const point = byDay.get(row.day)

    if (!point) {
      continue
    }

    if (row.provider === 'claudeCode') {
      point.claudeTokens += row.totalTokens
    } else if (row.provider === 'codex') {
      point.codexTokens += row.totalTokens
    } else {
      point.geminiTokens += row.totalTokens
    }

    point.totalTokens += row.totalTokens
    point.turns += row.turns
  }

  return points
}
