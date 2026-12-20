import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  buildDailySeries,
  formatAgentLabel,
  formatCompactTokens,
  formatDeltaPercent,
  formatUsd,
  type UsageResponse,
} from '../../lib/usage'
import { UsageView } from './UsageView'

const GENERATED_AT = Date.UTC(2026, 11, 18, 12, 0, 0)

function sampleUsage(overrides: Partial<UsageResponse> = {}): UsageResponse {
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
        day: '2026-12-17',
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        inputTokens: 900_000,
        outputTokens: 100_000,
        totalTokens: 1_000_000,
        turns: 20,
        reportedCostUsd: 6.5,
      },
      {
        day: '2026-12-18',
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        inputTokens: 800_000,
        outputTokens: 100_000,
        totalTokens: 900_000,
        turns: 30,
        reportedCostUsd: 4.8,
      },
      {
        day: '2026-12-18',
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
        ticketKey: 'DSDR-2471',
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
        ticketKey: 'DSDR-2470',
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
            { name: '5h', usedPercent: 42, resetsAt: Date.UTC(2026, 11, 18, 13, 0, 0), limited: false },
            { name: '7d', usedPercent: 18, resetsAt: null, limited: false },
          ],
          limited: false,
          resetsAt: null,
          usingOverage: false,
          plan: 'pro',
          updatedAt: GENERATED_AT,
        },
      },
      {
        provider: 'codex',
        displayName: 'Codex',
        quota: {
          windows: [{ name: '5h', usedPercent: 74, resetsAt: Date.UTC(2026, 11, 18, 11, 20, 0), limited: false }],
          limited: false,
          resetsAt: null,
          usingOverage: false,
          plan: 'plus',
          updatedAt: GENERATED_AT,
        },
      },
    ],
    ...overrides,
  }
}

describe('usage formatters', () => {
  it('formats compact token counts, USD amounts, deltas, and agent labels cleanly', () => {
    expect(formatCompactTokens(0)).toBe('0')
    expect(formatCompactTokens(850)).toBe('850')
    expect(formatCompactTokens(1_500)).toBe('1.5k')
    expect(formatCompactTokens(184_000)).toBe('184k')
    expect(formatCompactTokens(1_200_000)).toBe('1.2M')

    expect(formatUsd(null)).toBe('—')
    expect(formatUsd(0)).toBe('$0.00')
    expect(formatUsd(0.002)).toBe('<$0.01')
    expect(formatUsd(31.4)).toBe('$31.40')

    expect(formatDeltaPercent(null)).toBe('No prior week data')
    expect(formatDeltaPercent(14.1)).toBe('+14% vs last week')
    expect(formatDeltaPercent(-6.4)).toBe('-6% vs last week')

    expect(formatAgentLabel('claudeCode', 'Sonnet')).toBe('Claude Code · Sonnet')
    expect(formatAgentLabel('codex', '')).toBe('Codex')
  })

  it('builds a continuous UTC daily series ending on generatedAt', () => {
    const series = buildDailySeries(3, GENERATED_AT, [
      {
        day: '2026-12-18',
        provider: 'claudeCode',
        model: 'Sonnet',
        inputTokens: 400,
        outputTokens: 100,
        totalTokens: 500,
        turns: 2,
        reportedCostUsd: 0.1,
      },
    ])

    expect(series.map((p) => p.day)).toEqual(['2026-12-16', '2026-12-17', '2026-12-18'])
    expect(series[0]?.totalTokens).toBe(0)
    expect(series[2]?.claudeTokens).toBe(500)
  })
})

describe('UsageView', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renders all 4 summary tiles, stacked CSS bars, QuotaMeter limits, and per-ticket table', async () => {
    const fetchMock = vi.fn(() => Promise.resolve(Response.json(sampleUsage())))
    vi.stubGlobal('fetch', fetchMock)

    const onOpenTicket = vi.fn()
    render(<UsageView onOpenTicket={onOpenTicket} />)

    expect(await screen.findByRole('heading', { name: 'Usage' })).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/usage?days=30', expect.objectContaining({ method: 'GET' }))

    // 4 summary tiles
    const summaryRegion = screen.getByRole('region', { name: 'Usage summary' })
    expect(within(summaryRegion).getByText('Tokens today')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('1.2M')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('48 turns · 6 tickets')).toBeInTheDocument()

    expect(within(summaryRegion).getByText('Tokens, 7 days')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('8.9M')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('+14% vs last week')).toBeInTheDocument()

    expect(within(summaryRegion).getByText('Reported cost, 7 days')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('$31.40')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('Claude Code only')).toBeInTheDocument()

    expect(within(summaryRegion).getByText('Agents running')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('3')).toBeInTheDocument()
    expect(within(summaryRegion).getByText('2 waiting')).toBeInTheDocument()

    // Stacked daily CSS bar chart
    const barsList = screen.getByRole('list', { name: 'Daily token bars' })
    const items = within(barsList).getAllByRole('listitem')
    expect(items).toHaveLength(14)
    const todayBar = screen.getByLabelText('2026-12-18: 1.2M tokens (Claude Code 900k, Codex 300k)')
    expect(todayBar).toBeInTheDocument()
    expect(todayBar.querySelector('.bg-primary')).not.toBeNull()
    expect(todayBar.querySelector('.bg-running')).not.toBeNull()

    // Reused QuotaMeter inside Subscription limits
    const limitsRegion = screen.getByRole('region', { name: 'Subscription limits' })
    expect(within(limitsRegion).getByLabelText('5h window 42% used')).toBeInTheDocument()
    expect(within(limitsRegion).getByLabelText('7d window 18% used')).toBeInTheDocument()
    expect(within(limitsRegion).getByLabelText('5h window 74% used')).toBeInTheDocument()

    // Per-ticket table
    const tableRegion = screen.getByRole('region', { name: 'Usage by ticket' })
    expect(within(tableRegion).getByText('DSDR-2471')).toBeInTheDocument()
    expect(within(tableRegion).getByText('Claude Code · Sonnet')).toBeInTheDocument()
    expect(within(tableRegion).getByText('$9.80')).toBeInTheDocument()

    expect(within(tableRegion).getByText('DSDR-2470')).toBeInTheDocument()
    expect(within(tableRegion).getByText('Codex · gpt-6.2-sol')).toBeInTheDocument()
    expect(within(tableRegion).getByText('—')).toBeInTheDocument()

    fireEvent.click(within(tableRegion).getByRole('button', { name: 'DSDR-2471' }))
    expect(onOpenTicket).toHaveBeenCalledWith('t-1')

    // Switching window selector re-queries /api/usage?days=7
    fireEvent.click(screen.getByRole('button', { name: '7d' }))
    expect(await screen.findByRole('button', { name: '7d', pressed: true })).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/usage?days=7', expect.objectContaining({ method: 'GET' }))
  })

  it('renders graceful empty states when no tokens, quotas, or tickets are recorded', async () => {
    const empty = sampleUsage({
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
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json(empty))))

    render(<UsageView />)

    expect(await screen.findByText('No token usage recorded in the last 30 days.')).toBeInTheDocument()
    expect(screen.getByText(/Subscription limits appear here once Claude Code or Codex reports quota/)).toBeInTheDocument()
    expect(screen.getByText('No ticket usage recorded in the last 30 days.')).toBeInTheDocument()
    expect(screen.getByText('No prior week data')).toBeInTheDocument()
  })

  it('shows Gemini CLI legend and stacked bar segment when Gemini usage is present', async () => {
    const withGemini = sampleUsage({
      daily: [
        ...sampleUsage().daily,
        {
          day: '2026-12-18',
          provider: 'geminiCli',
          model: 'gemini-2.5-pro',
          inputTokens: 150_000,
          outputTokens: 50_000,
          totalTokens: 200_000,
          turns: 4,
          reportedCostUsd: null,
        },
      ],
    })
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json(withGemini))))

    render(<UsageView />)

    const chartRegion = await screen.findByRole('region', { name: 'Tokens per day' })
    expect(within(chartRegion).getByText('Gemini CLI')).toBeInTheDocument()
    const todayBar = screen.getByLabelText('2026-12-18: 1.4M tokens (Claude Code 900k, Codex 300k, Gemini CLI 200k)')
    expect(todayBar.querySelector('.bg-success')).not.toBeNull()
  })

  it('shows an error alert and retries on failure', async () => {
    let calls = 0
    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        calls += 1

        if (calls === 1) {
          return Promise.resolve(new Response(JSON.stringify({ error: 'Database unavailable.' }), { status: 503 }))
        }

        return Promise.resolve(Response.json(sampleUsage()))
      }),
    )

    render(<UsageView />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Database unavailable.')

    fireEvent.click(within(alert).getByRole('button', { name: 'Retry' }))
    expect(await screen.findByText('1.2M')).toBeInTheDocument()
  })
})
