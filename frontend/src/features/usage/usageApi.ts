import { api } from '../../lib/api'
import type { ProviderKind, ProviderQuota } from '../providers/providerApi'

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

export interface UsageResponse {
  days: number
  generatedAt: number
  summary: UsageSummary
  daily: DailyUsageRow[]
  byTicket: TicketUsageRow[]
  quotas: ProviderQuotaSummary[]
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

export const getUsage = (days = 30, signal?: AbortSignal) => api<UsageResponse>(`/api/usage?days=${days}`, { signal })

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

export function formatUsd(amount: number | null): string {
  if (amount === null || !Number.isFinite(amount)) {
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

export function formatDeltaPercent(delta: number | null): string {
  if (delta === null || !Number.isFinite(delta)) {
    return 'No prior week data'
  }

  const rounded = Math.round(delta)

  if (rounded > 0) {
    return `+${rounded}% vs last week`
  }

  return `${rounded}% vs last week`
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
  const count = Math.max(1, Math.min(90, Math.round(days)))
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
