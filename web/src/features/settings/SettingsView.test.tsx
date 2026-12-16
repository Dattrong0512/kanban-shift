import { useState } from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { Theme } from '../../lib/theme'
import { SettingsView, type SettingsTab } from './SettingsView'

const sampleSystem = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 74.2, activeAgents: 1, queueLength: 3 }

describe('SettingsView', () => {
  it('renders Diagnostics telemetry and expandable Runtime details', () => {
    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="light"
        onThemeChange={vi.fn()}
        tab="diagnostics"
        onTabChange={vi.fn()}
      />,
    )

    expect(screen.getByRole('heading', { name: 'Settings' })).toHaveClass('font-serif', 'font-medium')
    expect(screen.getByText('RAM 74 MB')).toBeInTheDocument()
    expect(screen.getByText('Agents: 1')).toBeInTheDocument()
    expect(screen.getByText('Queue: 3')).toBeInTheDocument()
    expect(screen.getByText('v0.1.0')).toBeInTheDocument()
    expect(screen.getByText('Connected')).toBeInTheDocument()

    const detailsToggle = screen.getByRole('button', { name: /Runtime details/ })
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(detailsToggle)
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText(/loopback SignalR channel/)).toBeInTheDocument()
  })

  it('shows waiting state in Diagnostics when telemetry has not arrived yet', () => {
    render(
      <SettingsView
        connection="disconnected"
        system={null}
        theme="light"
        onThemeChange={vi.fn()}
        tab="diagnostics"
        onTabChange={vi.fn()}
      />,
    )

    expect(screen.getByText('Disconnected')).toBeInTheDocument()
    expect(screen.getByText(/Waiting for runtime telemetry/)).toBeInTheDocument()
  })

  it('lets users switch between Light, Dark, and System themes in Appearance', () => {
    const onThemeChange = vi.fn()

    function Harness() {
      const [tab, setTab] = useState<SettingsTab>('appearance')
      const [theme, setTheme] = useState<Theme>('light')
      return (
        <SettingsView
          connection="connected"
          system={sampleSystem}
          theme={theme}
          onThemeChange={(next) => {
            setTheme(next)
            onThemeChange(next)
          }}
          tab={tab}
          onTabChange={setTab}
        />
      )
    }

    render(<Harness />)

    expect(screen.getByRole('radio', { name: /Light/ })).toHaveAttribute('aria-checked', 'true')
    fireEvent.click(screen.getByRole('radio', { name: /Dark/ }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')
    expect(screen.getByRole('radio', { name: /Dark/ })).toHaveAttribute('aria-checked', 'true')

    fireEvent.click(screen.getByRole('radio', { name: /System/ }))
    expect(onThemeChange).toHaveBeenCalledWith('system')
    expect(screen.getByRole('radio', { name: /System/ })).toHaveAttribute('aria-checked', 'true')
  })
})
