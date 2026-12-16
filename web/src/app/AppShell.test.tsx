import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppShell, PANEL } from './AppShell'
import { StatusBadge } from '../components/StatusBadge'
import { COLUMNS } from '../lib/workflow'

const system = { version: '0.1.0', startedAt: 0, workingSetMb: 61.4, activeAgents: 0, queueLength: 0 }

describe('AppShell', () => {
  it('renders every workflow column and the status bar', () => {
    render(<AppShell connection="connected" system={system} />)
    for (const c of COLUMNS) expect(screen.getByRole('heading', { name: c.label })).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent('Connected')
    expect(screen.getByText('RAM 61 MB')).toBeInTheDocument()
  })

  it('opens the command palette with Ctrl+K, runs a command, and starts empty when reopened', () => {
    render(<AppShell connection="connected" system={null} />)
    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const input = screen.getByRole('combobox', { name: /command or ticket key/ })
    fireEvent.change(input, { target: { value: 'light theme' } })
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(screen.queryByRole('dialog', { name: 'Command palette' })).not.toBeInTheDocument()
    expect(document.documentElement).toHaveClass('light')

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const reopened = screen.getByRole('combobox', { name: /command or ticket key/ })
    expect(reopened).toHaveValue('')
    expect(screen.getAllByRole('option').length).toBeGreaterThan(1)
  })

  it('collapses and expands the sidebar with [ and ]', () => {
    render(<AppShell connection="connected" system={null} />)
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: '[' })
    expect(screen.getByRole('button', { name: 'Board' })).not.toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: ']' })
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
  })

  it('resizes the right panel from the keyboard within limits', () => {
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

  it('shows a non-colour cue when disconnected', () => {
    render(<AppShell connection="reconnecting" system={null} />)
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent('Reconnecting')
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
  it('always renders text next to the icon', () => {
    render(<StatusBadge status="failed" />)
    expect(screen.getByText('Failed')).toBeInTheDocument()
  })
})
