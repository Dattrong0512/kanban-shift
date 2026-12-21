import { useEffect, useState } from 'react'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'

function DockCounter({ id }: { id: string }) {
  return (
    <section aria-label="Agent terminals" data-testid={id}>
      Real dock instance
    </section>
  )
}

describe('TicketWorkspaceOverlay', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('keeps the single mounted dock inline when closed and renders no dialog or backdrop', () => {
    render(
      <TicketWorkspaceOverlay
        open={false}
        projectId="p1"
        ticketId={null}
        onClose={vi.fn()}
        chatPane={<div>Chat pane body</div>}
        infoPanel={<div>Info panel body</div>}
        changesPanel={<div>Changes body</div>}
        dock={<DockCounter id="dock-one" />}
      />,
    )

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByTestId('ticket-workspace-backdrop')).not.toBeInTheDocument()
    expect(screen.getByTestId('dock-one')).toBeInTheDocument()
    expect(screen.queryByText('Chat pane body')).not.toBeInTheDocument()
    expect(screen.queryByText('Info panel body')).not.toBeInTheDocument()
    expect(screen.queryByText('Changes body')).not.toBeInTheDocument()
  })

  it('opens a Vibe-Kanban split workspace with Changes/Terminal/Both toggles, Info drawer, Custom launch overflow, Escape close, and focus restoration without remounting the dock', () => {
    let dockMounts = 0
    const onEnsureTerminal = vi.fn()
    const onOpenCustomTerminalDialog = vi.fn()

    function TrackedDock() {
      useEffect(() => {
        dockMounts += 1
      }, [])

      return (
        <section aria-label="Agent terminals" data-testid="tracked-dock">
          Single real dock
        </section>
      )
    }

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
            ticketId={open ? 't1' : null}
            nestedOverlayOpen={nestedOverlayOpen}
            onEnsureTerminal={onEnsureTerminal}
            onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
            onClose={() => setOpen(false)}
            chatPane={<div data-testid="chat-pane">Chat pane</div>}
            infoPanel={<div data-testid="info-pane">Info drawer body</div>}
            changesPanel={<div data-testid="changes-pane">Changes pane</div>}
            dock={<TrackedDock />}
          />
        </div>
      )
    }

    const { rerender } = render(<Harness />)
    expect(dockMounts).toBe(1)

    const card = screen.getByRole('button', { name: 'Open card' })
    card.focus()
    fireEvent.click(card)

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    const backBtn = within(dialog).getByRole('button', { name: 'Back to board' })
    expect(backBtn).toHaveFocus()
    expect(dockMounts).toBe(1)
    expect(within(dialog).getByTestId('chat-pane')).toBeInTheDocument()
    expect(within(dialog).getByTestId('tracked-dock')).toBeInTheDocument()
    expect(within(dialog).getByRole('region', { name: 'Workspace changes' })).toContainElement(
      screen.getByTestId('changes-pane'),
    )
    // No duplicate WorkspaceChangesHeader branch bar.
    expect(within(dialog).queryByText('Code changes')).not.toBeInTheDocument()

    // Desktop right-pane mode toggles switch between Changes, Terminal, and Both without remounting the dock.
    const modeGroup = within(dialog).getByRole('group', { name: 'Workspace pane mode' })
    const changesBtn = within(modeGroup).getByRole('button', { name: /^Changes/ })
    const terminalBtn = within(modeGroup).getByRole('button', { name: 'Terminal' })
    const bothBtn = within(modeGroup).getByRole('button', { name: 'Both' })

    expect(terminalBtn).toHaveAttribute('aria-pressed', 'true')

    fireEvent.click(changesBtn)
    expect(changesBtn).toHaveAttribute('aria-pressed', 'true')
    expect(dockMounts).toBe(1)

    fireEvent.click(bothBtn)
    expect(bothBtn).toHaveAttribute('aria-pressed', 'true')
    expect(onEnsureTerminal).toHaveBeenCalledWith('t1')
    expect(dockMounts).toBe(1)

    fireEvent.click(terminalBtn)
    expect(terminalBtn).toHaveAttribute('aria-pressed', 'true')
    expect(dockMounts).toBe(1)

    // Narrow 4-way switcher toggles Chat / Changes / Terminal / Info.
    const narrowGroup = within(dialog).getByRole('group', { name: 'Workspace view' })
    expect(within(narrowGroup).getByRole('button', { name: 'Chat' })).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(within(narrowGroup).getByRole('button', { name: /^Changes/ }))
    expect(within(narrowGroup).getByRole('button', { name: /^Changes/ })).toHaveAttribute('aria-pressed', 'true')

    // Info drawer is collapsed by default and toggles cleanly via the navbar Info button.
    expect(within(dialog).queryByTestId('info-pane')).not.toBeInTheDocument()
    const infoBtn = within(dialog).getByRole('button', { name: 'Open ticket info' })
    fireEvent.click(infoBtn)
    expect(within(dialog).getByTestId('info-pane')).toBeInTheDocument()
    expect(within(dialog).getByRole('complementary', { name: 'Ticket info drawer' })).toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Close ticket info' }))
    expect(within(dialog).queryByTestId('info-pane')).not.toBeInTheDocument()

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
    expect(dockMounts).toBe(1)
  })

  it('wires renderChatPane callbacks to focus Changes and Terminal without remounting the dock', () => {
    const onEnsureTerminal = vi.fn()

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p1"
        ticketId="t1"
        onEnsureTerminal={onEnsureTerminal}
        onClose={vi.fn()}
        renderChatPane={({ onFocusChanges, onFocusTerminal }) => (
          <div>
            <button type="button" onClick={onFocusChanges}>
              Jump changes
            </button>
            <button type="button" onClick={onFocusTerminal}>
              Jump terminal
            </button>
          </div>
        )}
        changesPanel={<div>Changes</div>}
        dock={<section aria-label="Agent terminals">Dock</section>}
      />,
    )

    const modeGroup = screen.getByRole('group', { name: 'Workspace pane mode' })
    fireEvent.click(screen.getByRole('button', { name: 'Jump changes' }))
    expect(within(modeGroup).getByRole('button', { name: /^Changes/ })).toHaveAttribute('aria-pressed', 'true')

    fireEvent.click(screen.getByRole('button', { name: 'Jump terminal' }))
    expect(within(modeGroup).getByRole('button', { name: 'Terminal' })).toHaveAttribute('aria-pressed', 'true')
    expect(onEnsureTerminal).toHaveBeenCalledWith('t1')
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
          dock={<section aria-label="Agent terminals">Dock</section>}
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
        dock={<section aria-label="Agent terminals">Dock</section>}
      />,
    )

    fireEvent.keyDown(screen.getByRole('button', { name: 'Keep running' }), { key: 'Escape' })
    expect(onClose).not.toHaveBeenCalled()
  })
})
