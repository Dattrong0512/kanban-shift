import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DockContainer } from '../../app/DockContainer'
import { DOCK } from './AgentDock'
import { loadPersistedDockState, savePersistedDockState } from './dockPersistence'

describe('DockContainer per-project persistence (B26)', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('persists and restores dock height and collapsed state independently per projectId', () => {
    savePersistedDockState('proj-a', { height: 440, collapsed: false })
    savePersistedDockState('proj-b', { height: 220, collapsed: true })

    const baseProps = {
      realtime: null,
      selectedTicketId: null,
      expandRequest: 0,
      onSelectTicket: vi.fn(),
      onOpenTerminal: vi.fn(),
      onResumeSessionInTerminal: vi.fn(async () => undefined),
      onRestartTerminal: vi.fn(),
      onHandBackTerminal: vi.fn(async () => undefined),
      onStopTerminal: vi.fn(),
    }

    const { rerender, unmount } = render(<DockContainer {...baseProps} projectId="proj-a" />)
    const dock = screen.getByRole('region', { name: 'Agent terminals' })
    expect(dock.style.height).toBe('440px')

    // Keyboard resize persists updated height for proj-a.
    const sep = screen.getByRole('separator', { name: 'Resize terminal dock' })
    fireEvent.keyDown(sep, { key: 'ArrowUp' })
    expect(dock.style.height).toBe('456px')
    expect(loadPersistedDockState('proj-a').height).toBe(456)

    // Collapsing persists collapsed=true for proj-a without affecting proj-b.
    fireEvent.click(screen.getByRole('button', { name: 'Collapse terminal dock' }))
    expect(dock.style.height).toBe(`${DOCK.collapsedHeight}px`)
    expect(loadPersistedDockState('proj-a').collapsed).toBe(true)

    // Switching to proj-b loads proj-b's own persisted state.
    rerender(<DockContainer {...baseProps} projectId="proj-b" />)
    expect(dock.style.height).toBe(`${DOCK.collapsedHeight}px`)
    fireEvent.click(screen.getByRole('button', { name: 'Expand terminal dock' }))
    expect(dock.style.height).toBe('220px')
    expect(loadPersistedDockState('proj-b')).toMatchObject({ height: 220, collapsed: false })

    // Remounting proj-a restores its saved height (456) and collapsed (true).
    unmount()
    render(<DockContainer {...baseProps} projectId="proj-a" />)
    const remountedDock = screen.getByRole('region', { name: 'Agent terminals' })
    expect(remountedDock.style.height).toBe(`${DOCK.collapsedHeight}px`)
    fireEvent.click(screen.getByRole('button', { name: 'Expand terminal dock' }))
    expect(remountedDock.style.height).toBe('456px')
  })
})
