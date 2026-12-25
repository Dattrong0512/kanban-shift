import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  buildDailySeries,
  formatAgentLabel,
  formatCompactTokens,
  formatDurationMs,
  formatPercent,
  formatResetCountdown,
  formatSpeed,
  formatUsd,
  type UsageResponse,
} from './usageApi'
import { deriveByModel, deriveHeatmap, deriveModelHealth, deriveOverview } from './usageDerive'
import { UsageView } from './UsageView'

const GENERATED_AT = Date.UTC(2026, 11, 20, 14, 51, 0)

function legacyUsage(overrides: Partial<UsageResponse> = {}): UsageResponse {
  return {
    days: 14,
    generatedAt: GENERATED_AT,
    summary: {
      tokensToday: 1_200_000,
      turnsToday: 48,
      ticketsToday: 6,
      tokens7Days: 8_900_000,
      previous7DaysTokens: 7_800_000,
      tokens7DaysDeltaPercent: 14.1,
      reportedCost7DaysUsd: 31.4,
      agentsRunning: 3,
      agentsWaiting: 2,
    },
    daily: [
      {
        day: '2026-12-19',
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        inputTokens: 900_000,
        outputTokens: 100_000,
        totalTokens: 1_000_000,
        turns: 20,
        reportedCostUsd: 6.5,
      },
      {
        day: '2026-12-20',
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        inputTokens: 800_000,
        outputTokens: 100_000,
        totalTokens: 900_000,
        turns: 30,
        reportedCostUsd: 4.8,
      },
      {
        day: '2026-12-20',
        provider: 'codex',
        model: 'gpt-6.2-sol',
        inputTokens: 250_000,
        outputTokens: 50_000,
        totalTokens: 300_000,
        turns: 18,
        reportedCostUsd: null,
      },
    ],
    byTicket: [
      {
        ticketId: 't-1',
        ticketKey: 'SHOP-1054',
        ticketTitle: 'Usage dashboard view',
        provider: 'claudeCode',
        model: 'Sonnet',
        turns: 31,
        inputTokens: 2_100_000,
        outputTokens: 184_000,
        totalTokens: 2_284_000,
        reportedCostUsd: 9.8,
      },
      {
        ticketId: 't-2',
        ticketKey: 'SHOP-1053',
        ticketTitle: 'ConPTY session resize',
        provider: 'codex',
        model: 'gpt-6.2-sol',
        turns: 17,
        inputTokens: 1_300_000,
        outputTokens: 96_000,
        totalTokens: 1_396_000,
        reportedCostUsd: null,
      },
    ],
    quotas: [
      {
        provider: 'claudeCode',
        displayName: 'Claude Code',
        quota: {
          windows: [
            { name: '5h', usedPercent: 42, resetsAt: GENERATED_AT + 2 * 3_600_000, limited: false },
            { name: '7d', usedPercent: 73.1, resetsAt: GENERATED_AT + 4 * 86_400_000, limited: false },
          ],
          limited: false,
          resetsAt: null,
          usingOverage: false,
          plan: 'pro',
          updatedAt: GENERATED_AT - 10 * 60_000,
        },
      },
      {
        provider: 'codex',
        displayName: 'Codex',
        quota: {
          windows: [
            { name: '5h', usedPercent: 100, resetsAt: GENERATED_AT + 1 * 3_600_000, limited: true },
            { name: '7d', usedPercent: 18, resetsAt: GENERATED_AT + 5 * 86_400_000, limited: false },
          ],
          limited: true,
          resetsAt: GENERATED_AT + 1 * 3_600_000,
          usingOverage: false,
          plan: 'plus',
          updatedAt: GENERATED_AT - 20 * 60_000,
        },
      },
    ],
    ...overrides,
  }
}

function richUsage(overrides: Partial<UsageResponse> = {}): UsageResponse {
  const base = legacyUsage()

  return {
    ...base,
    days: 7,
    overview: {
      requestCount: 282,
      successCount: 280,
      errorCount: 2,
      requestSparkline: [0, 12, 34, 80, 14, 92, 50],
      totalTokens: 60_810_000,
      inputTokens: 60_380_000,
      outputTokens: 430_000,
      cacheReadTokens: 54_210_000,
      cacheCreationTokens: 1_200_000,
      cacheHitPercent: 89.8,
      tokenSparkline: [0, 4_000_000, 12_000_000, 21_000_000, 5_000_000, 15_000_000, 3_810_000],
      totalCostUsd: 18.75,
      reportedCostUsd: 12.5,
      estimatedCostUsd: 6.25,
      pricedRequests: 200,
      totalRequests: 282,
      costSparkline: [0, 1.2, 3.1, 6.4, 1.5, 4.9, 1.65],
      periodStartMs: GENERATED_AT - 7 * 86_400_000,
      periodEndMs: GENERATED_AT,
      periodResetsAtMs: GENERATED_AT + 7 * 86_400_000,
    },
    heatmap: Array.from({ length: 35 }, (_, idx) => ({
      bucketStartMs: GENERATED_AT - (34 - idx) * 3_600_000,
      label: `${String(idx % 24).padStart(2, '0')}:00`,
      tokens: idx % 5 === 0 ? (idx + 1) * 200_000 : 0,
      requests: idx % 5 === 0 ? idx + 2 : 0,
      costUsd: idx % 5 === 0 ? Number(((idx + 1) * 0.25).toFixed(2)) : null,
    })),
    failures: [
      { provider: 'claudeCode', model: null, reason: 'auth_expired', count: 3, lastAtMs: GENERATED_AT - 60_000 },
    ],
    modelHealth: [
      {
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        successRate: 99,
        buckets: [
          { bucketStartMs: GENERATED_AT - 3 * 3_600_000, okCount: 14, errorCount: 0, rateLimitCount: 0 },
          { bucketStartMs: GENERATED_AT - 2 * 3_600_000, okCount: 10, errorCount: 1, rateLimitCount: 0 },
          { bucketStartMs: GENERATED_AT - 1 * 3_600_000, okCount: 0, errorCount: 0, rateLimitCount: 0 },
        ],
      },
      {
        provider: 'codex',
        model: 'gpt-6.2-sol',
        successRate: 100,
        buckets: [
          { bucketStartMs: GENERATED_AT - 3 * 3_600_000, okCount: 0, errorCount: 0, rateLimitCount: 0 },
          { bucketStartMs: GENERATED_AT - 2 * 3_600_000, okCount: 8, errorCount: 0, rateLimitCount: 0 },
          { bucketStartMs: GENERATED_AT - 1 * 3_600_000, okCount: 12, errorCount: 0, rateLimitCount: 0 },
        ],
      },
    ],
    byModel: [
      {
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        requests: 200,
        successCount: 198,
        errorCount: 2,
        inputTokens: 43_460_000,
        outputTokens: 300_000,
        cacheReadTokens: 39_000_000,
        totalTokens: 43_760_000,
        sharePercent: 72.0,
        costUsd: 12.5,
        costSharePercent: 66.7,
      },
      {
        provider: 'codex',
        model: 'gpt-6.2-sol',
        requests: 82,
        successCount: 82,
        errorCount: 0,
        inputTokens: 16_920_000,
        outputTokens: 130_000,
        cacheReadTokens: 15_210_000,
        totalTokens: 17_050_000,
        sharePercent: 28.0,
        costUsd: 6.25,
        costSharePercent: 33.3,
      },
    ],
    byProject: [
      {
        projectId: 'proj-1',
        projectName: 'kanban-shift',
        requests: 220,
        tokens: 48_000_000,
        costUsd: 14.5,
        ticketCount: 5,
      },
      {
        projectId: 'proj-2',
        projectName: 'docs-site',
        requests: 62,
        tokens: 12_810_000,
        costUsd: 4.25,
        ticketCount: 2,
      },
    ],
    recentRequests: [
      {
        id: 'turn-1',
        atMs: GENERATED_AT - 120_000,
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        projectId: 'proj-1',
        ticketId: 't-1',
        ticketKey: 'SHOP-1054',
        status: 'ok',
        errorCode: null,
        inputTokens: 82_000,
        outputTokens: 2_400,
        cacheHitPercent: 91.2,
        totalTokens: 84_400,
        costUsd: 0.42,
        durationMs: 4_800,
        ttftMs: 920,
      },
      {
        id: 'turn-2',
        atMs: GENERATED_AT - 600_000,
        provider: 'codex',
        model: 'gpt-6.2-sol',
        projectId: 'proj-1',
        ticketId: 't-2',
        ticketKey: 'SHOP-1053',
        status: 'rate_limited',
        errorCode: 'HTTP_429',
        inputTokens: 14_000,
        outputTokens: 0,
        cacheHitPercent: null,
        totalTokens: 14_000,
        costUsd: null,
        durationMs: 1_200,
        ttftMs: null,
      },
    ],
    recentErrors: [
      {
        id: 'turn-2',
        atMs: GENERATED_AT - 600_000,
        provider: 'codex',
        model: 'gpt-6.2-sol',
        projectId: 'proj-1',
        ticketId: 't-2',
        ticketKey: 'SHOP-1053',
        status: 'rate_limited',
        errorCode: 'HTTP_429',
        inputTokens: 14_000,
        outputTokens: 0,
        cacheHitPercent: null,
        totalTokens: 14_000,
        costUsd: null,
        durationMs: 1_200,
        ttftMs: null,
      },
    ],
    quotaSnapshots: [
      {
        provider: 'claudeCode',
        profileId: 'prof-1',
        accountLabel: 'workspace-pro@example.com',
        plan: 'Pro',
        observedAtMs: GENERATED_AT - 2 * 86_400_000,
        windows: [
          {
            name: '7d',
            usedPercent: 2.7,
            resetsAt: GENERATED_AT + 44 * 3_600_000,
            limited: false,
          },
          {
            name: '5h',
            usedPercent: 95.9,
            resetsAt: GENERATED_AT - 3_600_000,
            limited: false,
          },
        ],
      },
    ],
    ...overrides,
  }
}

function createRoutedFetch(usageHandler: (url: string, init?: RequestInit) => Response | Promise<Response>) {
  return vi.fn((input: string | URL | Request, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

    if (url === '/api/projects') {
      return Promise.resolve(
        Response.json([
          {
            id: 'proj-1',
            name: 'kanban-shift',
            repoPath: 'C:/repo/kanban-shift',
            currentBranch: 'main',
            inSyncedFolder: false,
            createdAt: 1,
            lastOpenedAt: 2,
          },
          {
            id: 'proj-2',
            name: 'docs-site',
            repoPath: 'C:/repo/docs-site',
            currentBranch: 'main',
            inSyncedFolder: false,
            createdAt: 1,
            lastOpenedAt: 2,
          },
        ]),
      )
    }

    if (url.includes('/quota/refresh')) {
      return Promise.resolve(Response.json({ ok: true }))
    }

    return Promise.resolve(usageHandler(url, init))
  })
}

describe('usage formatters and derivations', () => {
  it('formats compact token counts, USD amounts, deltas, speed, duration, percent, and reset countdowns cleanly', () => {
    expect(formatCompactTokens(0)).toBe('0')
    expect(formatCompactTokens(850)).toBe('850')
    expect(formatCompactTokens(1_500)).toBe('1.5k')
    expect(formatCompactTokens(184_000)).toBe('184k')
    expect(formatCompactTokens(1_200_000)).toBe('1.2M')

    expect(formatUsd(null)).toBe('—')
    expect(formatUsd(0)).toBe('$0.00')
    expect(formatUsd(0.002)).toBe('<$0.01')
    expect(formatUsd(31.4)).toBe('$31.40')

    expect(formatAgentLabel('claudeCode', 'Sonnet')).toBe('Claude Code · Sonnet')
    expect(formatAgentLabel('codex', '')).toBe('Codex')

    expect(formatSpeed(null)).toBe('—')
    expect(formatSpeed(159.43)).toBe('159.4 tok/s')

    expect(formatPercent(null)).toBe('—')
    expect(formatPercent(94.44)).toBe('94.4%')

    expect(formatDurationMs(null)).toBe('—')
    expect(formatDurationMs(450)).toBe('450ms')
    expect(formatDurationMs(6_200)).toBe('6.2s')
    expect(formatDurationMs((60 * 110 + 6) * 1000)).toBe('1h 50m 6s')

    expect(formatResetCountdown(GENERATED_AT - 1_000, GENERATED_AT)).toEqual({
      text: 'Likely reset',
      likelyReset: true,
    })
    expect(formatResetCountdown(GENERATED_AT + 44 * 3_600_000, GENERATED_AT)).toEqual({
      text: 'Resets in 1d 20h',
      likelyReset: false,
    })
  })

  it('builds a continuous UTC daily series ending on generatedAt', () => {
    const series = buildDailySeries(3, GENERATED_AT, [
      {
        day: '2026-12-20',
        provider: 'claudeCode',
        model: 'Sonnet',
        inputTokens: 400,
        outputTokens: 100,
        totalTokens: 500,
        turns: 2,
        reportedCostUsd: 0.1,
      },
    ])

    expect(series.map((p) => p.day)).toEqual(['2026-12-18', '2026-12-19', '2026-12-20'])
    expect(series[0]?.totalTokens).toBe(0)
    expect(series[2]?.claudeTokens).toBe(500)
  })

  it('gracefully derives overview, heatmap, model health, and model distribution from legacy payload fields', () => {
    const payload = legacyUsage()
    const overview = deriveOverview(payload)
    const heatmap = deriveHeatmap(payload)
    const health = deriveModelHealth(payload)
    const byModel = deriveByModel(payload)

    expect(overview.requestCount).toBe(68)
    expect(overview.totalTokens).toBe(2_200_000)
    expect(overview.cacheHitPercent).toBeNull()
    expect(overview.totalCostUsd).toBeCloseTo(11.3, 2)
    expect(overview.pricedRequests).toBe(50)

    expect(heatmap).toHaveLength(14)
    expect(health).toHaveLength(2)
    expect(byModel[0]?.model).toBe('claude-sonnet-5-5')
    expect(byModel[0]?.sharePercent).toBeCloseTo((1_900_000 / 2_200_000) * 100, 1)
  })
})

describe('UsageView', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders Overview KPI cards, heatmap, models, limits, failures and project/ticket breakdown', async () => {
    const fetchMock = createRoutedFetch(() => Response.json(richUsage()))
    vi.stubGlobal('fetch', fetchMock)

    const onOpenTicket = vi.fn()
    render(<UsageView onOpenTicket={onOpenTicket} />)

    expect(await screen.findByRole('heading', { name: 'Usage' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Export CSV' })).toHaveAttribute('href', expect.stringContaining('/api/usage/export.csv?days=7&period=weekly'))

    // Top 3 KPI cards
    const overviewRegion = await screen.findByRole('region', { name: 'Usage overview' })
    expect(within(overviewRegion).getByText('Request count')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('282')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('280 Success')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('2 Error')).toBeInTheDocument()

    expect(within(overviewRegion).getByText('Total tokens')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('60.8M')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('89.8%')).toBeInTheDocument()

    expect(within(overviewRegion).getByText('Cost')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('$18.75')).toBeInTheDocument()
    expect(within(overviewRegion).getByText('Priced 200 / 282 requests')).toBeInTheDocument()

    // Usage heatmap + toggle (renders compact square grid tiles without stretching)
    const heatmapRegion = screen.getByRole('region', { name: 'Usage heatmap' })
    const tokenHeatmapGrid = within(heatmapRegion).getByRole('grid', { name: 'Usage heatmap by tokens' })
    expect(tokenHeatmapGrid).toBeInTheDocument()
    expect(tokenHeatmapGrid.className).toContain('inline-grid')
    expect(tokenHeatmapGrid.className).toContain('w-fit')
    const firstHeatmapCell = within(tokenHeatmapGrid).getAllByRole('button')[0]
    expect(firstHeatmapCell?.className).toContain('size-[14px]')
    fireEvent.click(within(heatmapRegion).getByRole('button', { name: 'Requests' }))
    expect(within(heatmapRegion).getByRole('grid', { name: 'Usage heatmap by requests' })).toBeInTheDocument()

    // One row per model, with its share, cost and requests over time
    expect(within(overviewRegion).getByText(/API cost estimate/)).toBeInTheDocument()
    const models = screen.getByRole('region', { name: 'Models' })
    const [, sonnet, codex] = within(models).getAllByRole('row')
    expect(sonnet).toHaveTextContent('claude-sonnet-5-5')
    expect(sonnet).toHaveTextContent('72.0%')
    expect(sonnet).toHaveTextContent('$12.50')
    expect(codex).toHaveTextContent('gpt-6.2-sol')

    // What is left of every limit
    const limits = screen.getByRole('region', { name: 'Limits left' })
    expect(within(limits).getByRole('progressbar', { name: 'Claude Code Weekly limit: 27% left' })).toBeInTheDocument()
    expect(within(limits).getByRole('progressbar', { name: 'Codex 5-hour limit: Reached' })).toBeInTheDocument()
    expect(within(limits).getByText('Resets in 4d')).toBeInTheDocument()

    // Why turns failed and what to do
    const failures = screen.getByRole('region', { name: 'Failures' })
    expect(within(failures).getByText('Sign-in expired')).toBeInTheDocument()
    expect(within(failures).getByText('Open Settings → Providers and sign in to Claude Code again.')).toBeInTheDocument()
    expect(within(failures).getByText(/before a model started/)).toBeInTheDocument()

    // Project usage & By ticket breakdown
    const breakdownRegion = screen.getByRole('region', { name: 'Project and ticket usage' })
    expect(within(breakdownRegion).getByText('kanban-shift')).toBeInTheDocument()
    fireEvent.click(within(breakdownRegion).getByRole('button', { name: 'SHOP-1054' }))
    expect(onOpenTicket).toHaveBeenCalledWith('t-1')
  })

  it('switches across all 4 sub-tabs (Overview, Requests, Errors, Quota) and refreshes provider quotas', async () => {
    const fetchMock = createRoutedFetch(() => Response.json(richUsage()))
    vi.stubGlobal('fetch', fetchMock)

    render(<UsageView />)
    await screen.findByRole('region', { name: 'Usage overview' })

    // Requests tab
    fireEvent.click(screen.getByRole('tab', { name: 'Requests' }))
    const requestsRegion = await screen.findByRole('region', { name: 'Recent requests' })
    expect(within(requestsRegion).getByText('SHOP-1054')).toBeInTheDocument()
    expect(within(requestsRegion).getByText('91.2%')).toBeInTheDocument()
    expect(within(requestsRegion).getByText('TTFT 920ms')).toBeInTheDocument()

    // Errors tab
    fireEvent.click(screen.getByRole('tab', { name: /Errors/ }))
    const errorsRegion = await screen.findByRole('region', { name: 'Recent errors' })
    expect(within(errorsRegion).getByText('HTTP_429')).toBeInTheDocument()
    expect(within(errorsRegion).getByText('Rate limited')).toBeInTheDocument()

    // Quota tab
    fireEvent.click(screen.getByRole('tab', { name: 'Quota' }))
    const subscriptionRegion = await screen.findByRole('region', { name: 'Subscription' })
    expect(within(subscriptionRegion).getByText('Claude Code · Pro')).toBeInTheDocument()
    expect(within(subscriptionRegion).getByText('Codex · Plus')).toBeInTheDocument()

    const providerLimitsRegion = screen.getByRole('region', { name: 'Provider quota limits' })
    expect(within(providerLimitsRegion).getByRole('progressbar', { name: /Claude Code Weekly limit 73\.1%/ })).toBeInTheDocument()
    expect(within(providerLimitsRegion).getByRole('progressbar', { name: /Claude Code 5-hour limit 42\.0%/ })).toBeInTheDocument()
    expect(within(providerLimitsRegion).getByText('Usage limit reached')).toBeInTheDocument()

    // Local offline quota snapshots including Likely reset badge
    const snapshotsRegion = screen.getByRole('region', { name: 'Local offline quota snapshots' })
    expect(within(snapshotsRegion).getByText('workspace-pro@example.com')).toBeInTheDocument()
    expect(within(snapshotsRegion).getByText('Likely reset')).toBeInTheDocument()
    expect(within(snapshotsRegion).getByText('Resets in 1d 20h')).toBeInTheDocument()

    // Refresh quota button triggers POST /api/providers/{kind}/quota/refresh
    fireEvent.click(within(subscriptionRegion).getByRole('button', { name: 'Refresh quota' }))
    await waitFor(() => {
      const calledUrls = fetchMock.mock.calls.map((call) => String(call[0]))
      expect(calledUrls).toContain('/api/providers/claudeCode/quota/refresh')
      expect(calledUrls).toContain('/api/providers/codex/quota/refresh')
    })
  })

  it('stays on the open page when new data arrives and returns to the first page for a new filter', async () => {
    const usage = richUsage()
    let generatedAt = usage.generatedAt
    const fetchMock = createRoutedFetch((url) => url.startsWith('/api/usage/turns')
      ? Response.json([{ ...usage.recentRequests![0], id: 'older', model: 'older-model' }])
      : Response.json({ ...usage, generatedAt: generatedAt++ }))
    vi.stubGlobal('fetch', fetchMock)
    const usageCalls = () => fetchMock.mock.calls.filter((call) => String(call[0]).startsWith('/api/usage?')).length

    render(<UsageView />)
    await screen.findByRole('region', { name: 'Usage overview' })
    fireEvent.click(screen.getByRole('tab', { name: 'Requests' }))
    fireEvent.click(await screen.findByRole('button', { name: 'Next' }))
    expect(await screen.findByText(/older-model/)).toBeInTheDocument()

    const before = usageCalls()
    fireEvent.click(screen.getByRole('button', { name: 'Refresh usage' }))
    await waitFor(() => expect(usageCalls()).toBe(before + 1))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh usage' }).querySelector('.animate-spin')).toBeNull())
    expect(screen.getByText(/^Page 2 of/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Provider: All providers' }))
    fireEvent.click(screen.getByRole('option', { name: 'Claude Code' }))
    expect(await screen.findByText(/^Page 1 of/)).toBeInTheDocument()
  })

  it('updates GET /api/usage query params when changing period, provider, and project filters', async () => {
    const fetchMock = createRoutedFetch(() => Response.json(richUsage()))
    vi.stubGlobal('fetch', fetchMock)
    const pick = async (from: string, option: string, query: string) => {
      fireEvent.click(await screen.findByRole('button', { name: from }))
      fireEvent.click(screen.getByRole('option', { name: option }))
      await waitFor(() => {
        const usageCalls = fetchMock.mock.calls.map((c) => String(c[0])).filter((u) => u.startsWith('/api/usage'))
        expect(usageCalls.at(-1)).toContain(query)
      })
    }

    render(<UsageView />)
    await screen.findByRole('region', { name: 'Usage overview' })

    fireEvent.click(screen.getByRole('button', { name: 'Usage period: Current weekly quota' }))
    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual([
      'Last 24 hours', 'Current weekly quota', 'Last 7 days', 'Last 14 days', 'Last 30 days',
    ])
    fireEvent.click(screen.getByRole('option', { name: 'Current weekly quota' }))

    await pick('Usage period: Current weekly quota', 'Last 24 hours', 'days=1&period=24h')
    await pick('Usage period: Last 24 hours', 'Last 30 days', 'days=30&period=30d')
    await pick('Provider: All providers', 'Claude Code', 'provider=claudeCode')
    await pick('Project: All projects', 'docs-site', 'projectId=proj-2')
  })

  it('shows the values of the point, cell and bar under the pointer', async () => {
    vi.stubGlobal('fetch', createRoutedFetch(() => Response.json(richUsage())))
    render(<UsageView />)
    const overview = await screen.findByRole('region', { name: 'Usage overview' })
    const box = (el: HTMLElement, width: number, height: number) =>
      vi.spyOn(el, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, width, height))
    const tip = () => screen.getByTestId('chart-tip').textContent

    // A trend line: the point nearest to the pointer, and the same with the arrow keys.
    const trend = within(overview).getByRole('group', { name: /^Request count trend/ })
    box(trend, 600, 28)
    fireEvent.pointerMove(trend, { clientX: 310 })
    expect(tip()).toMatch(/^80 req/)
    fireEvent.keyDown(trend, { key: 'ArrowRight' })
    expect(tip()).toMatch(/^14 req/)
    fireEvent.pointerLeave(trend)
    expect(screen.queryByTestId('chart-tip')).not.toBeInTheDocument()

    // A cell of the heatmap shows all three metrics.
    const cell = within(screen.getByRole('grid', { name: 'Usage heatmap by tokens' })).getAllByRole('button')[5]!
    fireEvent.pointerEnter(cell)
    expect(tip()).toBe('1.2M tokens7 req · $1.5005:00')
    fireEvent.pointerLeave(cell)

    // A bar of the health timeline.
    const bar = within(screen.getByRole('list', { name: 'claude-sonnet-5-5 health buckets' })).getAllByRole('listitem')[1]!
    fireEvent.pointerEnter(bar)
    expect(tip()).toMatch(/^Mixed \/ rate-limited: 11 requests10 ok · 1 error · 0 rate-limited/)
    fireEvent.pointerLeave(bar)
  })

  it('sends negated local - UTC tzOffsetMinutes to GET /api/usage for positive, negative, and zero offsets', async () => {
    const cases: Array<{ browserOffset: number; expectedQuery: string }> = [
      { browserOffset: -420, expectedQuery: 'tzOffsetMinutes=420' },
      { browserOffset: 300, expectedQuery: 'tzOffsetMinutes=-300' },
      { browserOffset: 0, expectedQuery: 'tzOffsetMinutes=0' },
    ]

    for (const testCase of cases) {
      const tzSpy = vi.spyOn(Date.prototype, 'getTimezoneOffset').mockReturnValue(testCase.browserOffset)
      const fetchMock = createRoutedFetch(() => Response.json(richUsage()))
      vi.stubGlobal('fetch', fetchMock)

      const { unmount } = render(<UsageView />)
      await screen.findByRole('region', { name: 'Usage overview' })

      const usageCalls = fetchMock.mock.calls.map((c) => String(c[0])).filter((u) => u.startsWith('/api/usage'))
      expect(usageCalls.some((u) => u.includes(testCase.expectedQuery))).toBe(true)
      expect(usageCalls.some((u) => u.includes('tzOffsetMinutes=-0'))).toBe(false)

      unmount()
      tzSpy.mockRestore()
    }
  })

  it('renders graceful empty states when usage and cost are absent', async () => {
    const empty = legacyUsage({
      days: 30,
      summary: {
        tokensToday: 0,
        turnsToday: 0,
        ticketsToday: 0,
        tokens7Days: 0,
        previous7DaysTokens: 0,
        tokens7DaysDeltaPercent: null,
        reportedCost7DaysUsd: 0,
        agentsRunning: 0,
        agentsWaiting: 0,
      },
      daily: [],
      byTicket: [],
      quotas: [
        { provider: 'claudeCode', displayName: 'Claude Code', quota: null },
        { provider: 'codex', displayName: 'Codex', quota: null },
      ],
    })
    vi.stubGlobal('fetch', createRoutedFetch(() => Response.json(empty)))

    render(<UsageView initialDays={30} />)

    expect(await screen.findByText('No model activity recorded in the selected period.')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Failures' })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Limits left' })).not.toBeInTheDocument()
    expect(screen.getByText('No ticket usage recorded in the last 30 days.')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('tab', { name: 'Errors' }))
    expect(await screen.findByText('No errors recorded in this period.')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('tab', { name: 'Quota' }))
    expect(await screen.findByText('No subscription plan reported yet')).toBeInTheDocument()
  })

  it('shows an error alert and retries cleanly on API failure', async () => {
    let usageCalls = 0
    vi.stubGlobal(
      'fetch',
      createRoutedFetch(() => {
        usageCalls += 1

        if (usageCalls === 1) {
          return new Response(JSON.stringify({ error: 'Database unavailable.' }), { status: 503 })
        }

        return Response.json(richUsage())
      }),
    )

    render(<UsageView />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Database unavailable.')

    fireEvent.click(within(alert).getByRole('button', { name: 'Retry' }))
    const recoveredOverview = await screen.findByRole('region', { name: 'Usage overview' })
    expect(within(recoveredOverview).getByText('60.8M')).toBeInTheDocument()
  })
})
