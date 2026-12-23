import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SessionStatsTrigger } from './SessionStatsPopover'
import type { SessionStatsDto } from './usageApi'

function sampleSessionStats(overrides: Partial<SessionStatsDto> = {}): SessionStatsDto {
  return {
    turns: 40,
    steps: 2076,
    actualModel: 'claude-opus-4-6',
    provider: 'claudeCode',
    inputTokens: 180_000_000,
    outputTokens: 1_800_000,
    cacheReadTokens: 170_000_000,
    cacheCreationTokens: 7_800_000,
    totalTokens: 189_600_000,
    contextUsedTokens: 120_000,
    contextWindow: 200_000,
    apiEquivalentUsd: 49.6,
    costSource: 'estimated',
    avgSpeedTokPerSec: 159.4,
    peakSpeedTokPerSec: 414.7,
    latestSpeedTokPerSec: 391.9,
    latestOutputTokens: 1_800,
    latestTtftMs: 9_900,
    cacheHitPercent: 94.4,
    modelTimeMs: (60 * 110 + 6) * 1000,
    toolTimeMs: (60 * 65 + 55) * 1000,
    firstTokenLatencyMs: 6_200,
    recentTurns: [
      { atMs: 1_000, outputTokens: 900, speedTokPerSec: 180.5, cacheHitPercent: 92.1, ttftMs: 5_400 },
      { atMs: 2_000, outputTokens: 1_400, speedTokPerSec: 265.2, cacheHitPercent: 95.8, ttftMs: 6_100 },
      { atMs: 3_000, outputTokens: 1_800, speedTokPerSec: 391.9, cacheHitPercent: 94.4, ttftMs: 9_900 },
    ],
    subagentCount: 64,
    subagentTokens: 1_560_000_000,
    combinedTotalTokens: 1_750_000_000,
    requestCount: 6682,
    toolCallCount: 9918,
    subagentCacheHitPercent: 96.4,
    subagentEstCostUsd: 517.9,
    combinedEstCostUsd: 567.5,
    streamMode: 'stream',
    ...overrides,
  }
}

describe('SessionStatsTrigger and SessionStatsPopover', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('opens popover, fetches session stats, renders dual-series sparkline, expands More statistics, and shows subagents', async () => {
    const fetchMock = vi.fn(() => Promise.resolve(Response.json(sampleSessionStats())))
    vi.stubGlobal('fetch', fetchMock)

    render(<SessionStatsTrigger sessionId="sess-42" />)

    const trigger = screen.getByTestId('session-stats-trigger')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    const dialog = await screen.findByRole('dialog', { name: 'Session statistics' })
    expect(dialog.className).toContain('max-h-[min(560px,calc(100vh-180px))]')
    expect(dialog.className).toContain('overflow-y-auto')
    expect(dialog.className).toContain('w-[348px]')
    expect(dialog.className).toContain('max-w-[calc(100vw-32px)]')
    expect(within(dialog).getByRole('heading', { name: 'Session statistics' })).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/sessions/sess-42/stats', expect.objectContaining({ method: 'GET' }))

    expect(await within(dialog).findByText('40 / 2076')).toBeInTheDocument()
    expect(within(dialog).getByText('claude-opus-4-6')).toBeInTheDocument()
    expect(within(dialog).getByText('189.6M')).toBeInTheDocument()
    expect(within(dialog).getByText('$49.60')).toBeInTheDocument()
    expect(within(dialog).getByText('159.4 tok/s')).toBeInTheDocument()
    expect(within(dialog).getByText('414.7 tok/s')).toBeInTheDocument()
    expect(within(dialog).getByText('391.9 tok/s')).toBeInTheDocument()
    expect(within(dialog).getByText('94.4%')).toBeInTheDocument()
    expect(within(dialog).getByText('Stream')).toBeInTheDocument()

    // Dual-series SVG sparkline rendered with non-wrapping, non-truncating header
    const sparklineTitle = within(dialog).getByText('Throughput & cache')
    expect(sparklineTitle.className).toContain('whitespace-nowrap')
    const sparklineAvg = within(dialog).getByText('Last 3 avg 279.2 tok/s')
    expect(sparklineAvg.className).toContain('whitespace-nowrap')
    expect(sparklineAvg.className).not.toContain('truncate')
    expect(within(dialog).getByTestId('throughput-cache-sparkline')).toBeInTheDocument()
    expect(within(dialog).getByText('Speed (tok/s)')).toBeInTheDocument()
    expect(within(dialog).getByText('Cache hit rate (%)')).toBeInTheDocument()

    // More statistics starts collapsed and expands on click
    expect(within(dialog).queryByText('Model time')).not.toBeInTheDocument()
    const moreBtn = within(dialog).getByRole('button', { name: 'More statistics' })
    fireEvent.click(moreBtn)
    expect(moreBtn).toHaveAttribute('aria-expanded', 'true')
    expect(within(dialog).getByText('Model time')).toBeInTheDocument()
    expect(within(dialog).getByText('1h 50m 6s')).toBeInTheDocument()
    expect(within(dialog).getByText('1h 5m 55s')).toBeInTheDocument()
    expect(within(dialog).getByText('6.2s')).toBeInTheDocument()

    // Subagents / Workflow steps section
    expect(within(dialog).getByText('Subagents / Workflow steps')).toBeInTheDocument()
    expect(within(dialog).getByText('6682 / 9918')).toBeInTheDocument()
    expect(within(dialog).getByText('96.4%')).toBeInTheDocument()
    expect(within(dialog).getByText('$517.90')).toBeInTheDocument()
    expect(within(dialog).getByText('$567.50')).toBeInTheDocument()

    // Pressing Escape closes dialog and restores focus to trigger
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: 'Session statistics' })).not.toBeInTheDocument()
    expect(document.activeElement).toBe(trigger)
  })

  it('displays em-dashes cleanly for null metrics without fabricating numbers', async () => {
    const sparse = sampleSessionStats({
      turns: 2,
      steps: 5,
      actualModel: null,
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
      requestCount: 0,
      toolCallCount: 0,
      streamMode: 'terminal',
    })
    const fetchMock = vi.fn(() => Promise.resolve(Response.json(sparse)))
    vi.stubGlobal('fetch', fetchMock)

    render(<SessionStatsTrigger ticketId="t-9" defaultExpandedMore />)

    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    const dialog = await screen.findByRole('dialog', { name: 'Session statistics' })

    expect(fetchMock).toHaveBeenCalledWith('/api/tickets/t-9/stats', expect.objectContaining({ method: 'GET' }))
    expect(await within(dialog).findByText('2 / 5')).toBeInTheDocument()
    expect(within(dialog).getByTestId('throughput-sparkline-empty')).toBeInTheDocument()
    expect(within(dialog).getByText('Terminal')).toBeInTheDocument()
    expect(within(dialog).queryByText('Subagents / Workflow steps')).not.toBeInTheDocument()

    // Every unavailable metric renders cleanly as '—'
    const dashes = within(dialog).getAllByText('—')
    expect(dashes.length).toBeGreaterThanOrEqual(8)
  })

  it('shows the context meter and lets an idle chat compact on demand', () => {
    const onCompact = vi.fn()
    render(<SessionStatsTrigger contextPercent={45} onCompact={onCompact} />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    expect(screen.getByRole('progressbar', { name: 'Context used' })).toHaveAttribute('value', '45')
    fireEvent.click(screen.getByRole('button', { name: 'Compact on next message' }))
    expect(onCompact).toHaveBeenCalledOnce()
  })

  it('renders trigger pill from fallbackTokenUsage in compact and full modes without requiring an API call', () => {
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)

    const fallback = {
      inputTokens: 10_000,
      outputTokens: 2_000,
      cacheReadInputTokens: 6_400,
      totalTokens: 18_400,
      contextWindow: 200_000,
      reportedCostUsd: 0.12,
    }

    const { rerender } = render(
      <SessionStatsTrigger fallbackTokenUsage={fallback} fallbackModel="claude-sonnet-5-5" />,
    )

    expect(screen.getByTestId('session-stats-trigger')).toHaveTextContent('18k · 39%')
    expect(fetchMock).not.toHaveBeenCalled()

    rerender(
      <SessionStatsTrigger fallbackTokenUsage={fallback} fallbackModel="claude-sonnet-5-5" compact />,
    )
    expect(screen.getByTestId('session-stats-trigger')).toHaveTextContent('18k')
    expect(screen.getByTestId('session-stats-trigger')).not.toHaveTextContent('39%')

    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    const dialog = screen.getByRole('dialog', { name: 'Session statistics' })
    expect(within(dialog).getByText('claude-sonnet-5-5')).toBeInTheDocument()
    expect(within(dialog).getByText('$0.12')).toBeInTheDocument()
  })
})
