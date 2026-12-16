import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { StatusBadge } from '../components/StatusBadge'
import { COLUMNS } from '../lib/workflow'
import { AppShell, PANEL } from './AppShell'

const system = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 61.4, activeAgents: 2, queueLength: 1 }

describe('AppShell', () => {
  beforeEach(() => {
    localStorage.clear()
    document.documentElement.classList.remove('dark')
    delete document.documentElement.dataset.theme
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renders every workflow column, puts connection in the top bar, and removes the bottom status bar', () => {
    render(<AppShell connection="connected" system={system} />)

    for (const c of COLUMNS) {
      expect(screen.getByRole('heading', { name: c.label })).toBeInTheDocument()
    }

    const header = screen.getByRole('banner', { name: 'Top bar' })
    const indicator = within(header).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Connected')
    expect(indicator).toHaveAttribute('title', 'Connected')
    expect(screen.queryByRole('contentinfo')).not.toBeInTheDocument()
    expect(screen.queryByText('RAM 61 MB')).not.toBeInTheDocument()
  })

  it('moves RAM, Agents, and Queue telemetry into Settings -> Diagnostics', () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } }))),
    )

    render(<AppShell connection="connected" system={system} />)

    fireEvent.click(screen.getByRole('button', { name: 'Settings' }))
    fireEvent.click(screen.getByRole('tab', { name: 'Diagnostics' }))

    expect(screen.getByText('RAM 61 MB')).toBeInTheDocument()
    expect(screen.getByText('Agents: 2')).toBeInTheDocument()
    expect(screen.getByText('Queue: 1')).toBeInTheDocument()
    expect(screen.getByText('v0.1.0')).toBeInTheDocument()
  })

  it('opens the command palette with Ctrl+K, switches between warm paper light, dark, and system themes, and starts empty when reopened', () => {
    render(<AppShell connection="connected" system={null} />)

    expect(document.documentElement).not.toHaveClass('dark')

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const input = screen.getByRole('combobox', { name: /command or ticket key/ })
    fireEvent.change(input, { target: { value: 'dark theme' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(screen.queryByRole('dialog', { name: 'Command palette' })).not.toBeInTheDocument()
    expect(document.documentElement).toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('dark')

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const secondInput = screen.getByRole('combobox', { name: /command or ticket key/ })
    expect(secondInput).toHaveValue('')
    expect(screen.getAllByRole('option').length).toBeGreaterThan(1)
    fireEvent.change(secondInput, { target: { value: 'system theme' } })
    fireEvent.keyDown(secondInput, { key: 'Enter' })

    expect(document.documentElement.dataset.theme).toBe('system')
  })

  it('collapses and expands the sidebar with [ and ]', () => {
    render(<AppShell connection="connected" system={null} />)
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: '[' })
    expect(screen.getByRole('button', { name: 'Board' })).not.toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: ']' })
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
  })

  it('resizes the right panel from the keyboard within Warm Paper limits (480px default, 360-760px)', () => {
    expect(PANEL).toEqual({ min: 360, max: 760, initial: 480 })
    render(<AppShell connection="connected" system={null} />)

    const sep = screen.getByRole('separator', { name: 'Resize right panel' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.initial))
    fireEvent.keyDown(sep, { key: 'ArrowLeft' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.initial + 16))
    fireEvent.keyDown(sep, { key: 'Home' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.max))
    fireEvent.keyDown(sep, { key: 'End' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.min))
    expect(screen.getByRole('complementary', { name: 'Ticket panel' }).style.width).toBe(`${PANEL.min}px`)
  })

  it('shows a visible non-colour cue in the top bar when disconnected', () => {
    render(<AppShell connection="reconnecting" system={null} />)
    const header = screen.getByRole('banner', { name: 'Top bar' })
    const indicator = within(header).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Reconnecting…')
    expect(indicator.querySelector('svg')).not.toBeNull()
  })

  it('opens directly on Settings when initialView is settings', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => Response.json([])))
    render(<AppShell connection="connected" system={null} initialView="settings" />)
    expect(await screen.findByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Settings' })).toHaveAttribute('aria-current', 'page')
    vi.unstubAllGlobals()
  })
})

afterEach(() => vi.unstubAllGlobals())

describe('StatusBadge', () => {
  it('always renders text next to the icon inside a pill chip', () => {
    render(<StatusBadge status="failed" />)
    const label = screen.getByText('Failed')
    expect(label).toBeInTheDocument()
    expect(label.closest('span.rounded-pill')).not.toBeNull()
  })
})
