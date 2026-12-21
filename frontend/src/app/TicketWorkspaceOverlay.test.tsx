import { useState } from 'react'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { resetWorkspaceLayoutForTests } from '../features/workspace'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'

describe('TicketWorkspaceOverlay', () => {
  beforeEach(() => {
    localStorage.clear()
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetWorkspaceLayoutForTests()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders nothing when closed', () => {
    render(
      <TicketWorkspaceOverlay
        open={false}
        projectId="p1"
        ticketId={null}
        onClose={vi.fn()}
        chatPane={<div>Chat pane body</div>}
        infoPanel={<div>Info panel body</div>}
        changesPanel={<div>Changes body</div>}
      />,
    )

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByText('Chat pane body')).not.toBeInTheDocument()
    expect(screen.queryByText('Info panel body')).not.toBeInTheDocument()
    expect(screen.queryByText('Changes body')).not.toBeInTheDocument()
  })

  it('opens full-viewport 4-zone workspace defaulting right pane to Changes (even with 0 changes), zero Activity/Logs leakage, theme toggle, Ticket accordion, terminal promotion, Escape close, and focus restoration', () => {
    const onOpenCustomTerminalDialog = vi.fn()
    const onOpenAgentCli = vi.fn()
    const onThemeChange = vi.fn()

    function Harness({ nestedOverlayOpen = false }: { nestedOverlayOpen?: boolean }) {
      const [open, setOpen] = useState(false)

      return (
        <div>
          <button type="button" data-card="t1" onClick={() => setOpen(true)}>
            Open card
          </button>
          <TicketWorkspaceOverlay
            open={open}
            projectId="p1"
            projectName="kanban-shift"
            ticketId={open ? 't1' : null}
            theme="light"
            onThemeChange={onThemeChange}
            nestedOverlayOpen={nestedOverlayOpen}
            onOpenAgentCli={onOpenAgentCli}
            onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
            onClose={() => setOpen(false)}
            chatPane={<div data-testid="chat-pane">Chat pane</div>}
            infoPanel={<div data-testid="info-pane">Ticket accordion body</div>}
          />
        </div>
      )
    }

    const { rerender } = render(<Harness />)
    const card = screen.getByRole('button', { name: 'Open card' })
    card.focus()
    fireEvent.click(card)

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    // Full-viewport fixed inset-0 with no wasted rounded-dialog modal frame!
    expect(dialog.className).toContain('fixed inset-0')
    expect(dialog.className).not.toContain('rounded-dialog')

    const backBtn = within(dialog).getByRole('button', { name: 'Back to board' })
    expect(backBtn).toHaveFocus()
    expect(within(dialog).getByTestId('chat-pane')).toBeInTheDocument()

    // PRIMARY DEFAULT right pane is ALWAYS 'changes' — even with 0 changes!
    const changesRegion = within(dialog).getByRole('region', { name: 'Workspace changes' })
    expect(within(changesRegion).getByText('No changes yet')).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Toggle changes pane' })).toHaveAttribute('aria-pressed', 'true')

    // ZERO Activity tab, ZERO Logs tab, ZERO project-global AgentDock leakage!
    expect(within(dialog).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('tab', { name: 'Logs' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Agent terminals' })).not.toBeInTheDocument()

    // Light/Dark theme toggle works directly inside workspace navbar!
    fireEvent.click(within(dialog).getByRole('button', { name: 'Switch to dark theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')

    // Right sidebar: Changes & Git expanded, Terminal & Ticket collapsed by default.
    expect(within(dialog).queryByTestId('info-pane')).not.toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: /^Ticket/ }))
    expect(within(dialog).getByTestId('info-pane')).toBeInTheDocument()

    // Clicking ⤢ promotes Terminal into Center-Right, and ⤡ collapses it back to Changes!
    fireEvent.click(within(dialog).getByRole('button', { name: 'Expand terminal to main pane' }))
    expect(within(dialog).getByTestId('promoted-workspace-terminal')).toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Workspace changes' })).not.toBeInTheDocument()

    const promotedPanel = within(dialog).getByTestId('promoted-workspace-terminal')
    fireEvent.click(within(promotedPanel).getByRole('button', { name: 'Collapse terminal to sidebar' }))
    expect(within(dialog).getByRole('region', { name: 'Workspace changes' })).toBeInTheDocument()

    // Demoted Custom launch… lives inside the ⋯ overflow menu.
    fireEvent.click(within(dialog).getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Custom launch…' }))
    expect(onOpenCustomTerminalDialog).toHaveBeenCalledWith('t1')

    // Escape is ignored while a nested overlay owns it.
    rerender(<Harness nestedOverlayOpen />)
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.getByRole('dialog')).toBeInTheDocument()

    // Escape closes once no nested overlay is open and restores focus to the card trigger.
    rerender(<Harness nestedOverlayOpen={false} />)
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(card).toHaveFocus()
  })

  it('wires renderChatPane callbacks to focus Changes and Open in CLI', () => {
    const onOpenAgentCli = vi.fn()

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p1"
        ticketId="t1"
        onOpenAgentCli={onOpenAgentCli}
        onClose={vi.fn()}
        renderChatPane={({ onFocusChanges, onFocusTerminal }) => (
          <div>
            <button type="button" onClick={onFocusChanges}>
              Jump changes
            </button>
            <button type="button" onClick={onFocusTerminal}>
              Jump CLI
            </button>
          </div>
        )}
        changesPanel={<div data-testid="custom-changes">Custom Changes</div>}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Jump changes' }))
    expect(screen.getByRole('button', { name: 'Toggle changes pane' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByTestId('custom-changes')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Jump CLI' }))
    expect(onOpenAgentCli).toHaveBeenCalledWith('t1')
  })

  it('stops bare j/k keydowns from propagating out to the Board window listener', () => {
    const onWindowKey = vi.fn()
    window.addEventListener('keydown', onWindowKey)

    try {
      render(
        <TicketWorkspaceOverlay
          open
          projectId="p1"
          ticketId="t1"
          onClose={vi.fn()}
          chatPane={<button type="button">Inside</button>}
          changesPanel={<div>Changes</div>}
        />,
      )

      fireEvent.keyDown(screen.getByRole('button', { name: 'Inside' }), { key: 'j' })
      expect(onWindowKey).not.toHaveBeenCalled()
    } finally {
      window.removeEventListener('keydown', onWindowKey)
    }
  })

  it('ignores Escape when an alertdialog is open inside the overlay', () => {
    const onClose = vi.fn()

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p1"
        ticketId="t1"
        onClose={onClose}
        chatPane={
          <div role="alertdialog" aria-label="Confirm action">
            <button type="button">Keep running</button>
          </div>
        }
        changesPanel={<div>Changes</div>}
      />,
    )

    fireEvent.keyDown(screen.getByRole('button', { name: 'Keep running' }), { key: 'Escape' })
    expect(onClose).not.toHaveBeenCalled()
  })
})
