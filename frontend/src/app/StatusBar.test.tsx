import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { StatusBar } from './StatusBar'

const window_ = (usedPercent: number) => ({ label: 'window', usedPercent, resetsAt: null })

function show(quotas: unknown) {
  vi.stubGlobal('fetch', vi.fn((input: string) => Promise.resolve(Response.json(String(input).includes('/api/usage') ? { quotas } : {}))))
  const props = { onThemeChange: vi.fn(), onOpenUsage: vi.fn(), onLogout: vi.fn() }
  render(<StatusBar connection="connected" theme="dark" {...props} />)
  return props
}

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('StatusBar', () => {
  it('shows the fullest window of each subscription and opens Usage', async () => {
    const { onOpenUsage } = show([
      { provider: 'claudeCode', displayName: 'Claude', quota: { windows: [window_(12), window_(91.4)] } },
      { provider: 'codex', displayName: 'Codex', quota: { windows: [window_(40)] } },
      { provider: 'antigravity', displayName: 'Antigravity', quota: null },
    ])

    expect(await screen.findByLabelText('Claude 91%')).toBeInTheDocument()
    expect(screen.getByLabelText('Codex 40%')).toBeInTheDocument()
    expect(screen.queryByLabelText(/Antigravity/)).toBeNull()

    fireEvent.click(screen.getByTitle('Used quota. Open Usage'))
    expect(onOpenUsage).toHaveBeenCalledOnce()
  })

  it('has no quota part without numbers, and switches the theme and signs out', () => {
    const { onThemeChange, onLogout } = show([])
    expect(screen.queryByText('Used')).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: 'Use system theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('system')
    fireEvent.click(screen.getByRole('button', { name: 'Sign out' }))
    expect(onLogout).toHaveBeenCalledOnce()
  })
})
