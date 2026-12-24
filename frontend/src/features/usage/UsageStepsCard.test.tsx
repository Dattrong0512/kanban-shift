import { fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { usageCsvUrl, type UsageAmount, type UsageBreakdown } from './usageApi'
import { UsageStepsCard } from './UsageStepsCard'

const amount = (requests: number, tokens: number, costUsd: number | null = null, timeMs: number | null = null): UsageAmount => ({ requests, tokens, costUsd, timeMs })

const breakdown: UsageBreakdown = {
  steps: [
    { step: 'implement', amount: amount(6, 7_500, 1.5, 65_000) },
    { step: 'codeReview', amount: amount(2, 1_500, 0.25) },
    { amount: amount(1, 1_000) },
  ],
  rework: { firstRuns: amount(5, 6_000, 1), rework: amount(3, 3_000, 0.75), unattributed: amount(1, 1_000) },
  tickets: [
    {
      ticketId: 't1',
      ticketKey: 'SHOP-1',
      ticketTitle: 'Sign in',
      total: amount(8, 9_000, 1.75, 65_000),
      steps: [
        { step: 'implement', amount: amount(6, 7_500, 1.5, 65_000) },
        { step: 'codeReview', amount: amount(2, 1_500, 0.25) },
      ],
      rework: { firstRuns: amount(5, 6_000, 1), rework: amount(3, 3_000, 0.75), unattributed: amount(0, 0) },
    },
    {
      total: amount(1, 1_000),
      steps: [{ amount: amount(1, 1_000) }],
      rework: { firstRuns: amount(0, 0), rework: amount(0, 0), unattributed: amount(1, 1_000) },
    },
  ],
}

describe('UsageStepsCard', () => {
  it('shows every step with its share, and the rest as unattributed', () => {
    render(<UsageStepsCard breakdown={breakdown} />)

    const steps = screen.getByRole('table', { name: 'Usage by workflow step' })
    const implement = within(steps).getByRole('rowheader', { name: 'Implement' }).closest('tr')!
    expect(within(implement).getByText('1m 5s')).toBeInTheDocument()
    expect(within(implement).getByText('$1.50')).toBeInTheDocument()
    expect(within(implement).getByRole('progressbar', { name: 'Implement: 75.0%' })).toBeInTheDocument()
    expect(within(steps).getByRole('rowheader', { name: 'Unattributed' })).toBeInTheDocument()
    expect(within(steps).getByRole('columnheader', { name: 'Estimated API cost' })).toBeInTheDocument()
    expect(screen.getByText('30.0% · 3.0k tokens · $0.75')).toBeInTheDocument()
  })

  it('opens the steps of a ticket and shows its share of rework', () => {
    const onOpenTicket = vi.fn()
    render(<UsageStepsCard breakdown={breakdown} onOpenTicket={onOpenTicket} />)

    const tickets = screen.getByRole('table', { name: 'Usage by ticket and step' })
    const row = within(tickets).getByRole('button', { name: 'SHOP-1' }).closest('tr')!
    expect(within(row).getByText('33.3%')).toBeInTheDocument()
    fireEvent.click(within(tickets).getByRole('button', { name: 'SHOP-1' }))
    expect(onOpenTicket).toHaveBeenCalledWith('t1')

    const toggle = within(tickets).getByRole('button', { name: 'Steps of SHOP-1' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    expect(within(tickets).getByText('Code Review')).toBeInTheDocument()
    expect(within(tickets).getByRole('button', { name: 'Steps of No ticket' })).toBeInTheDocument()
  })

  it('exports with the current filter', () => {
    expect(usageCsvUrl({ days: 7, period: '7d', provider: 'codex', projectId: 'p 1', tzOffsetMinutes: 420 })).toBe(
      '/api/usage/export.csv?days=7&period=7d&projectId=p+1&provider=codex&tzOffsetMinutes=420',
    )
  })
})
