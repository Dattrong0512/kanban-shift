import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { ProviderQuota } from '../lib/providers'
import { QuotaMeter } from './QuotaMeter'

const quota = (over: Partial<ProviderQuota> = {}): ProviderQuota => ({
  windows: [
    { name: '5h', usedPercent: 39.4, resetsAt: 1797248400000, limited: false },
    { name: '7d', usedPercent: 92, resetsAt: 1797645600000, limited: false },
  ],
  limited: false,
  resetsAt: null,
  usingOverage: false,
  plan: null,
  updatedAt: 1797237673736,
  ...over,
})

describe('QuotaMeter (D5)', () => {
  it('shows each window as text, not colour alone', () => {
    render(<QuotaMeter quota={quota({ usingOverage: true })} />)

    expect(screen.getByLabelText('5h window 39% used')).toBeInTheDocument()
    expect(screen.getByLabelText('7d window 92% used')).toBeInTheDocument()
    expect(screen.getByText('Using overage')).toBeInTheDocument()
  })

  it('announces a reached limit with its reset time', () => {
    render(<QuotaMeter quota={quota({ limited: true, resetsAt: 1797248400000 })} />)

    expect(screen.getByRole('status')).toHaveTextContent(/Usage limit reached · resets/)
  })
})
