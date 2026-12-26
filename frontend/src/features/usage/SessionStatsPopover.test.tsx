import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SessionStatsTrigger } from './SessionStatsPopover'
import { autoCompactOptions, contextLimit, formatContextTokens, loadAutoCompact } from './autoCompactApi'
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
  afterEach(async () => {
    // The saved size is shared by all popovers: put it back to Default.
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ thresholdTokens: null }))))
    await loadAutoCompact()
    vi.unstubAllGlobals()
  })

  it('opens on the context, and keeps speed, cost, cache and subagents under More statistics', async () => {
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
    expect(within(dialog).getByRole('heading', { name: 'Context' })).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/sessions/sess-42/stats', expect.objectContaining({ method: 'GET' }))

    expect(await within(dialog).findByText('120K / 200K')).toBeInTheDocument()

    // More statistics starts collapsed and expands on click
    for (const hidden of ['40 / 2076', '159.4 tok/s', '94.4%', 'Throughput & cache', 'Subagents / Workflow steps', 'Model time']) {
      expect(within(dialog).queryByText(hidden)).not.toBeInTheDocument()
    }

    const moreBtn = within(dialog).getByRole('button', { name: 'More statistics' })
    fireEvent.click(moreBtn)
    expect(moreBtn).toHaveAttribute('aria-expanded', 'true')
    expect(within(dialog).getByText('40 / 2076')).toBeInTheDocument()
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

  it('leaves out rows without a value instead of showing dashes', async () => {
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
    expect(within(dialog).queryByText('Throughput & cache')).not.toBeInTheDocument()
    expect(within(dialog).getByText('Terminal')).toBeInTheDocument()
    expect(within(dialog).queryByText('Subagents / Workflow steps')).not.toBeInTheDocument()

    expect(within(dialog).queryByText(/—/)).not.toBeInTheDocument()
    for (const missing of ['Actual model', 'Average speed', 'Cache hit', 'API equivalent', 'Tool time']) {
      expect(within(dialog).queryByText(missing)).not.toBeInTheDocument()
    }
  })

  it('shows the context meter and lets an idle chat compact on demand', () => {
    const onCompact = vi.fn()
    render(<SessionStatsTrigger contextPercent={45} onCompact={onCompact} />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    expect(screen.getByRole('progressbar', { name: 'Context used' })).toHaveAttribute('aria-valuenow', '45')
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
      <SessionStatsTrigger fallbackTokenUsage={fallback} fallbackModel="claude-sonnet-5-6" />,
    )

    expect(screen.getByTestId('session-stats-trigger')).toHaveTextContent('18k · 39%')
    expect(fetchMock).not.toHaveBeenCalled()

    rerender(
      <SessionStatsTrigger fallbackTokenUsage={fallback} fallbackModel="claude-sonnet-5-6" compact />,
    )
    expect(screen.getByTestId('session-stats-trigger')).toHaveTextContent('18k')
    expect(screen.getByTestId('session-stats-trigger')).not.toHaveTextContent('39%')

    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    const dialog = screen.getByRole('dialog', { name: 'Session statistics' })
    fireEvent.click(within(dialog).getByRole('button', { name: 'More statistics' }))
    expect(within(dialog).getByText('claude-sonnet-5-6')).toBeInTheDocument()
    expect(within(dialog).getByText('$0.12')).toBeInTheDocument()
  })

  function stubSetting(stats: SessionStatsDto, saved: number | null, save?: (tokens: number | null) => Response) {
    const puts: unknown[] = []
    let stored = saved
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url !== '/api/settings/auto-compact') {
          return Promise.resolve(Response.json(stats))
        }

        if (init?.method === 'PUT') {
          const body = JSON.parse(String(init.body)) as { thresholdTokens: number | null }
          puts.push(body)

          if (save) {
            return Promise.resolve(save(body.thresholdTokens))
          }

          stored = body.thresholdTokens
        }

        return Promise.resolve(Response.json({ thresholdTokens: stored }))
      }),
    )
    return puts
  }

  it('measures the context against the chosen size, lists only reported parts, and saves a new choice', async () => {
    const puts = stubSetting(
      sampleSessionStats({
        contextUsedTokens: 153_200,
        contextWindow: 1_000_000,
        contextBreakdown: { input: 3_000, cached: 150_000, output: 200 },
      }),
      500_000,
    )
    render(<SessionStatsTrigger sessionId="sess-1" />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    const dialog = screen.getByRole('dialog', { name: 'Session statistics' })

    expect(await within(dialog).findByText('153.2K / 500K')).toBeInTheDocument()
    expect(within(dialog).getByText('Used 31%')).toBeInTheDocument()
    const bar = within(dialog).getByRole('progressbar', { name: 'Context used' })
    expect(bar).toHaveAttribute('aria-valuenow', '31')
    const rows = within(within(dialog).getByRole('list', { name: 'Context details' })).getAllByRole('listitem')
    expect(rows.map((row) => row.textContent)).toEqual([
      'Cached input150K30.0%',
      'New input3K0.6%',
      'Output2000.0%',
      'Free space346.8K69.4%',
    ])

    const picker = within(dialog).getByRole('button', { name: 'Auto-compact at: 500K' })
    expect(picker).toHaveAccessibleDescription('A lower value uses less of your limits. Older messages are summarized sooner.')
    fireEvent.click(picker)
    expect(within(dialog).getByRole('option', { name: '500K' })).toHaveAttribute('aria-selected', 'true')
    fireEvent.click(within(dialog).getByRole('option', { name: '200K' }))
    expect(await within(dialog).findByText('153.2K / 200K')).toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Auto-compact at: 200K' }))
    fireEvent.click(within(dialog).getByRole('option', { name: /^Default/ }))
    expect(await within(dialog).findByText('153.2K / 1M')).toBeInTheDocument()
    expect(puts).toEqual([{ thresholdTokens: 200_000 }, { thresholdTokens: null }])
  })

  it('marks the sizes that are already reached, and closes only the list on Escape', async () => {
    stubSetting(sampleSessionStats({ contextUsedTokens: 153_200, contextWindow: 200_000 }), null)
    render(<SessionStatsTrigger sessionId="sess-1" />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    await screen.findByText('153.2K / 200K')
    fireEvent.click(screen.getByRole('button', { name: 'Auto-compact at: Default' }))

    const list = screen.getByRole('listbox', { name: 'Auto-compact at' })
    expect(within(list).getAllByRole('option').map((option) => option.textContent)).toEqual([
      'Defaultthe CLI decides',
      '100Kcompacts on the next message',
      '125Kcompacts on the next message',
      '150Kcompacts on the next message',
      '175K',
      '200K',
    ])

    fireEvent.keyDown(document.activeElement!, { key: 'Escape' })
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: 'Session statistics' })).toBeInTheDocument()
  })

  it('shows the numbers of the part under the pointer and marks its row', async () => {
    stubSetting(
      sampleSessionStats({
        contextUsedTokens: 100_000,
        contextWindow: 200_000,
        contextBreakdown: { input: 20_000, cached: 80_000, output: 0 },
      }),
      null,
    )
    render(<SessionStatsTrigger sessionId="sess-1" />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    await screen.findByText('100K / 200K')
    const bar = screen.getByTestId('context-bar')
    vi.spyOn(bar, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 200, 20))

    for (const [x, text] of [[10, 'Cached input80K40.0%'], [90, 'New input20K10.0%'], [150, 'Free space100K50.0%']] as const) {
      fireEvent.pointerMove(bar, { clientX: x })
      expect(within(bar).getByTestId('chart-tip')).toHaveTextContent(text)
    }

    fireEvent.pointerLeave(bar)
    expect(screen.queryByTestId('chart-tip')).not.toBeInTheDocument()

    const [cachedRow] = screen.getAllByRole('listitem')
    fireEvent.pointerEnter(cachedRow!)
    expect(within(bar).getByTestId('chart-tip')).toHaveTextContent('Cached input80K40.0%')
  })

  it('says that the size is unknown and still lets the user choose', async () => {
    const puts = stubSetting(sampleSessionStats({ contextUsedTokens: null, contextWindow: null }), null)
    render(<SessionStatsTrigger sessionId="sess-1" />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    expect(screen.getByText('The agent has not reported its context size yet.')).toBeInTheDocument()
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Auto-compact at: Default' }))
    expect(screen.getAllByRole('option').slice(1).map((option) => option.textContent)).toEqual([
      '100K', '125K', '150K', '175K', '200K', '225K', '250K', '300K', '400K', '500K', '750K', '1M',
    ])
    fireEvent.click(screen.getByRole('option', { name: '750K' }))
    expect(await screen.findByRole('button', { name: 'Auto-compact at: 750K' })).toBeInTheDocument()
    expect(puts).toEqual([{ thresholdTokens: 750_000 }])
  })

  it('keeps the saved choice and shows the reason when saving fails', async () => {
    stubSetting(sampleSessionStats(), 100_000, () => Response.json({ error: 'The database is busy.' }, { status: 500 }))
    render(<SessionStatsTrigger sessionId="sess-1" />)
    fireEvent.click(screen.getByTestId('session-stats-trigger'))
    expect(await screen.findByText('120K / 100K')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Auto-compact at: 100K' }))
    fireEvent.click(screen.getByRole('option', { name: '200K' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('The database is busy.')
    expect(screen.getByRole('button', { name: 'Auto-compact at: 100K' })).toBeInTheDocument()
  })

  it('offers sizes up to the window plus the saved one, and never measures beyond the window', () => {
    expect(autoCompactOptions(200_000, null)).toEqual([100_000, 125_000, 150_000, 175_000, 200_000])
    expect(autoCompactOptions(125_000, 500_000)).toEqual([100_000, 125_000, 500_000])
    expect(contextLimit(200_000, 500_000)).toBe(200_000)
    expect(contextLimit(null, null)).toBeNull()
    expect([999, 1_000, 153_249, 999_999, 1_000_000].map(formatContextTokens)).toEqual(['999', '1K', '153.2K', '1M', '1M'])
  })
})
