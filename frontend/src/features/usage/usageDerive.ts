import type { AgentTokenUsage } from '../agents/agentApi'
import type { ProviderKind } from '../providers/providerApi'
import {
  buildDailySeries,
  formatProviderName,
  type ModelHealthRow,
  type ModelUsageRow,
  type ProjectUsageRow,
  type QuotaSnapshot,
  type SessionStatsDto,
  type UsageHeatmapBucket,
  type UsageOverview,
  type UsageResponse,
  type UsageTurnRow,
} from './usageApi'

const DAY_MS = 86_400_000
const FIVE_HOURS_MS = 5 * 3_600_000
const SEVEN_DAYS_MS = 7 * DAY_MS

function finiteOrZero(value: number | null | undefined): number {
  if (typeof value === 'number' && Number.isFinite(value) && value >= 0) {
    return value
  }

  return 0
}

function finiteOrNull(value: number | null | undefined): number | null {
  if (typeof value === 'number' && Number.isFinite(value)) {
    return value
  }

  return null
}

function findWeeklyReset(data: UsageResponse): number | null {
  let earliest: number | null = null

  for (const entry of data.quotas) {
    if (!entry.quota) {
      continue
    }

    for (const w of entry.quota.windows) {
      const lower = w.name.toLowerCase()
      const isWeekly = lower.includes('7d') || lower.includes('week')

      if (isWeekly && w.resetsAt !== null && (earliest === null || w.resetsAt < earliest)) {
        earliest = w.resetsAt
      }
    }
  }

  return earliest
}

export function deriveOverview(data: UsageResponse): UsageOverview {
  if (data.overview) {
    return data.overview
  }

  const series = buildDailySeries(data.days, data.generatedAt, data.daily)
  const costByDay = new Map<string, number>()
  let requestCount = 0
  let totalTokens = 0
  let inputTokens = 0
  let outputTokens = 0
  let pricedRequests = 0
  let reportedCostSum = 0
  let hasAnyCost = false

  for (const row of data.daily) {
    requestCount += row.turns
    totalTokens += row.totalTokens
    inputTokens += row.inputTokens
    outputTokens += row.outputTokens

    if (row.reportedCostUsd !== null && Number.isFinite(row.reportedCostUsd)) {
      hasAnyCost = true
      reportedCostSum += row.reportedCostUsd
      pricedRequests += row.turns
      costByDay.set(row.day, (costByDay.get(row.day) ?? 0) + row.reportedCostUsd)
    }
  }

  if (data.daily.length === 0 && data.byTicket.length > 0) {
    for (const row of data.byTicket) {
      requestCount += row.turns
      totalTokens += row.totalTokens
      inputTokens += row.inputTokens
      outputTokens += row.outputTokens

      if (row.reportedCostUsd !== null && Number.isFinite(row.reportedCostUsd)) {
        hasAnyCost = true
        reportedCostSum += row.reportedCostUsd
        pricedRequests += row.turns
      }
    }
  }

  const requestSparkline = series.map((point) => point.turns)
  const tokenSparkline = series.map((point) => point.totalTokens)
  const costSparkline = series.map((point) => costByDay.get(point.day) ?? 0)
  const totalCostUsd = hasAnyCost ? reportedCostSum : null

  return {
    requestCount,
    successCount: requestCount,
    errorCount: 0,
    requestSparkline,
    totalTokens,
    inputTokens,
    outputTokens,
    cacheReadTokens: 0,
    cacheCreationTokens: 0,
    cacheHitPercent: null,
    tokenSparkline,
    totalCostUsd,
    reportedCostUsd: totalCostUsd,
    estimatedCostUsd: null,
    pricedRequests,
    totalRequests: requestCount,
    costSparkline,
    periodStartMs: data.generatedAt - Math.max(1, data.days) * DAY_MS,
    periodEndMs: data.generatedAt,
    periodResetsAtMs: findWeeklyReset(data),
  }
}

export function deriveHeatmap(data: UsageResponse): UsageHeatmapBucket[] {
  if (data.heatmap && data.heatmap.length > 0) {
    return data.heatmap
  }

  const series = buildDailySeries(data.days, data.generatedAt, data.daily)
  const costByDay = new Map<string, number | null>()

  for (const row of data.daily) {
    if (row.reportedCostUsd === null) {
      continue
    }

    const prev = costByDay.get(row.day) ?? 0
    costByDay.set(row.day, prev + row.reportedCostUsd)
  }

  return series.map((point) => {
    const parts = point.day.split('-')
    const year = Number(parts[0] ?? 2026)
    const month = Number(parts[1] ?? 1) - 1
    const day = Number(parts[2] ?? 1)
    const bucketStartMs = Date.UTC(year, month, day)
    const label = `${String(month + 1).padStart(2, '0')}/${String(day).padStart(2, '0')}`

    return {
      bucketStartMs,
      label,
      tokens: point.totalTokens,
      requests: point.turns,
      costUsd: costByDay.get(point.day) ?? null,
    }
  })
}

export function deriveModelHealth(data: UsageResponse): ModelHealthRow[] {
  if (data.modelHealth && data.modelHealth.length > 0) {
    return data.modelHealth
  }

  if (data.daily.length === 0) {
    return []
  }

  const series = buildDailySeries(data.days, data.generatedAt, data.daily)
  const models = new Map<string, { provider: ProviderKind; model: string; byDay: Map<string, number> }>()

  for (const row of data.daily) {
    const modelName = row.model.trim() || formatProviderName(row.provider)
    const key = `${row.provider}:${modelName}`
    let entry = models.get(key)

    if (!entry) {
      entry = { provider: row.provider, model: modelName, byDay: new Map<string, number>() }
      models.set(key, entry)
    }

    entry.byDay.set(row.day, (entry.byDay.get(row.day) ?? 0) + row.turns)
  }

  const rows: ModelHealthRow[] = []

  for (const entry of models.values()) {
    let totalOk = 0
    const buckets = series.map((point) => {
      const okCount = entry.byDay.get(point.day) ?? 0
      totalOk += okCount
      const parts = point.day.split('-')
      const bucketStartMs = Date.UTC(Number(parts[0] ?? 2026), Number(parts[1] ?? 1) - 1, Number(parts[2] ?? 1))

      return {
        bucketStartMs,
        okCount,
        errorCount: 0,
        rateLimitCount: 0,
      }
    })

    rows.push({
      provider: entry.provider,
      model: entry.model,
      successRate: totalOk > 0 ? 100 : null,
      buckets,
    })
  }

  return rows
}

export function deriveByModel(data: UsageResponse): ModelUsageRow[] {
  if (data.byModel && data.byModel.length > 0) {
    return data.byModel
  }

  const map = new Map<
    string,
    {
      provider: ProviderKind
      model: string
      requests: number
      inputTokens: number
      outputTokens: number
      totalTokens: number
      costUsd: number
      hasCost: boolean
    }
  >()

  for (const row of data.daily) {
    const modelName = row.model.trim() || formatProviderName(row.provider)
    const key = `${row.provider}:${modelName}`
    let acc = map.get(key)

    if (!acc) {
      acc = {
        provider: row.provider,
        model: modelName,
        requests: 0,
        inputTokens: 0,
        outputTokens: 0,
        totalTokens: 0,
        costUsd: 0,
        hasCost: false,
      }
      map.set(key, acc)
    }

    acc.requests += row.turns
    acc.inputTokens += row.inputTokens
    acc.outputTokens += row.outputTokens
    acc.totalTokens += row.totalTokens

    if (row.reportedCostUsd !== null && Number.isFinite(row.reportedCostUsd)) {
      acc.hasCost = true
      acc.costUsd += row.reportedCostUsd
    }
  }

  const list = [...map.values()].sort((a, b) => b.totalTokens - a.totalTokens)
  const grandTokens = list.reduce((sum, item) => sum + item.totalTokens, 0)
  const grandCost = list.reduce((sum, item) => sum + (item.hasCost ? item.costUsd : 0), 0)

  return list.map((item) => ({
    provider: item.provider,
    model: item.model,
    requests: item.requests,
    successCount: item.requests,
    errorCount: 0,
    inputTokens: item.inputTokens,
    outputTokens: item.outputTokens,
    cacheReadTokens: 0,
    totalTokens: item.totalTokens,
    sharePercent: grandTokens > 0 ? (item.totalTokens / grandTokens) * 100 : 0,
    costUsd: item.hasCost ? item.costUsd : null,
    costSharePercent: item.hasCost && grandCost > 0 ? (item.costUsd / grandCost) * 100 : null,
  }))
}

export function deriveByProject(data: UsageResponse): ProjectUsageRow[] {
  if (data.byProject && data.byProject.length > 0) {
    return data.byProject
  }

  return []
}

export function deriveRecentRequests(data: UsageResponse): UsageTurnRow[] {
  if (data.recentRequests) {
    return data.recentRequests
  }

  return []
}

export function deriveRecentErrors(data: UsageResponse): UsageTurnRow[] {
  if (data.recentErrors) {
    return data.recentErrors
  }

  if (data.recentRequests) {
    return data.recentRequests.filter((row) => row.status !== 'ok')
  }

  return []
}

export function deriveQuotaSnapshots(data: UsageResponse): QuotaSnapshot[] {
  if (data.quotaSnapshots && data.quotaSnapshots.length > 0) {
    return data.quotaSnapshots
  }

  const snapshots: QuotaSnapshot[] = []

  for (const entry of data.quotas) {
    if (!entry.quota) {
      continue
    }

    snapshots.push({
      provider: entry.provider,
      profileId: null,
      accountLabel: entry.displayName,
      plan: entry.quota.plan,
      observedAtMs: entry.quota.updatedAt,
      windows: entry.quota.windows.map((w) => ({
        name: w.name,
        usedPercent: w.usedPercent,
        resetsAt: w.resetsAt,
        limited: w.limited,
      })),
    })
  }

  return snapshots
}

export function computeWindowPacePercent(
  windowName: string,
  resetsAtMs: number | null | undefined,
  explicitPacePercent?: number | null,
  nowMs = Date.now(),
): number | null {
  if (explicitPacePercent !== undefined && explicitPacePercent !== null && Number.isFinite(explicitPacePercent)) {
    return Math.max(0, Math.min(100, explicitPacePercent))
  }

  if (resetsAtMs === null || resetsAtMs === undefined || !Number.isFinite(resetsAtMs)) {
    return null
  }

  const remainingMs = resetsAtMs - nowMs

  if (remainingMs <= 0) {
    return null
  }

  const lower = windowName.toLowerCase()
  let durationMs: number | null = null

  if (lower.includes('7d') || lower.includes('week')) {
    durationMs = SEVEN_DAYS_MS
  } else if (lower.includes('5h') || lower.includes('5-hour') || lower.includes('5 hour')) {
    durationMs = FIVE_HOURS_MS
  }

  if (durationMs === null || remainingMs >= durationMs) {
    return null
  }

  const elapsedPct = ((durationMs - remainingMs) / durationMs) * 100
  return Math.max(1, Math.min(99, elapsedPct))
}

export function deriveFallbackSessionStats(
  fallback: AgentTokenUsage | null | undefined,
  model?: string | null,
  provider?: ProviderKind | null,
): SessionStatsDto | null {
  if (!fallback) {
    return null
  }

  const inputTokens = finiteOrZero(fallback.inputTokens)
  const outputTokens = finiteOrZero(fallback.outputTokens)
  const cacheReadTokens = finiteOrZero(fallback.cacheReadInputTokens)
  const cacheCreationTokens = finiteOrZero(fallback.cacheCreationInputTokens)
  const explicitTotal = finiteOrNull(fallback.totalTokens)
  const totalTokens =
    explicitTotal !== null && explicitTotal > 0
      ? explicitTotal
      : inputTokens + outputTokens + cacheReadTokens + cacheCreationTokens

  if (totalTokens <= 0 && fallback.reportedCostUsd === null) {
    return null
  }

  const cacheDenominator = inputTokens + cacheReadTokens + cacheCreationTokens
  const cacheHitPercent =
    cacheReadTokens > 0 && cacheDenominator > 0 ? (cacheReadTokens / cacheDenominator) * 100 : null
  const reportedCost = provider && provider !== 'claudeCode' ? null : finiteOrNull(fallback.reportedCostUsd)

  return {
    turns: 0,
    steps: 0,
    actualModel: model ?? null,
    provider: provider ?? null,
    inputTokens,
    outputTokens,
    cacheReadTokens,
    cacheCreationTokens,
    totalTokens,
    contextUsedTokens: null,
    contextWindow: finiteOrNull(fallback.contextWindow),
    apiEquivalentUsd: reportedCost,
    costSource: reportedCost !== null ? 'reported' : 'none',
    avgSpeedTokPerSec: null,
    peakSpeedTokPerSec: null,
    latestSpeedTokPerSec: null,
    latestOutputTokens: outputTokens > 0 ? outputTokens : null,
    latestTtftMs: null,
    cacheHitPercent,
    modelTimeMs: null,
    toolTimeMs: null,
    firstTokenLatencyMs: null,
    recentTurns: [],
    subagentCount: 0,
    subagentTokens: 0,
    combinedTotalTokens: totalTokens,
    requestCount: 0,
    toolCallCount: 0,
    subagentCacheHitPercent: null,
    subagentEstCostUsd: null,
    combinedEstCostUsd: reportedCost,
    streamMode: 'idle',
  }
}
