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
        ticketPanel={<div>Ticket panel body</div>}
        changesPanel={<div>Changes body</div>}
        dock={<DockCounter id="dock-one" />}
      />,
    )

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByTestId('ticket-workspace-backdrop')).not.toBeInTheDocument()
    expect(screen.getByTestId('dock-one')).toBeInTheDocument()
    expect(screen.queryByText('Ticket panel body')).not.toBeInTheDocument()
    expect(screen.queryByText('Changes body')).not.toBeInTheDocument()
  })

  it('opens a modal workspace with Back to board, layout/mobile switchers, Escape close, and focus restoration without remounting the dock', () => {
    let dockMounts = 0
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
            onClose={() => setOpen(false)}
            ticketPanel={<div data-testid="workflow-pane">Workflow pane</div>}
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
    expect(within(dialog).getByTestId('workflow-pane')).toBeInTheDocument()
    expect(within(dialog).getByTestId('tracked-dock')).toBeInTheDocument()
    expect(within(dialog).getByRole('region', { name: 'Workspace changes' })).toContainElement(
      screen.getByTestId('changes-pane'),
    )

    // Desktop layout switcher hides/shows panes without unmounting the single dock.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Workflow' }))
    expect(within(dialog).getByRole('button', { name: 'Workflow' })).toHaveAttribute('aria-pressed', 'true')
    expect(dockMounts).toBe(1)

    fireEvent.click(within(dialog).getByRole('button', { name: 'Terminal' }))
    expect(within(dialog).getByRole('button', { name: 'Terminal' })).toHaveAttribute('aria-pressed', 'true')
    expect(dockMounts).toBe(1)

    fireEvent.click(within(dialog).getByRole('button', { name: 'Split' }))
    expect(within(dialog).getByRole('button', { name: 'Split' })).toHaveAttribute('aria-pressed', 'true')

    // Mobile switcher toggles Activity and Changes pressed state.
    const changesToggle = within(dialog).getByRole('button', { name: 'Changes' })
    const activityToggle = within(dialog).getByRole('button', { name: 'Activity' })
    expect(activityToggle).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(changesToggle)
    expect(changesToggle).toHaveAttribute('aria-pressed', 'true')
    expect(activityToggle).toHaveAttribute('aria-pressed', 'false')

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
          ticketPanel={<button type="button">Inside</button>}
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
        ticketPanel={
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
