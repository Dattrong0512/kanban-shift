import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { CommandPalette } from './CommandPalette'

describe('CommandPalette', () => {
  it('filters by every word, moves with arrows, runs with Enter and closes with Escape', () => {
    const board = vi.fn()
    const ticket = vi.fn()
    const onClose = vi.fn()
    const commands = [
      { id: 'a', label: 'Go to Board', run: board },
      { id: 'b', label: 'PROJ-7 Sign in', hint: 'Ticket', run: ticket },
      { id: 'c', label: 'PROJ-8 Sign out', hint: 'Ticket', run: vi.fn() },
    ]
    render(<CommandPalette open commands={commands} onClose={onClose} />)

    const input = screen.getByRole('combobox', { name: /command or ticket key/ })
    expect(input).toHaveFocus()
    fireEvent.change(input, { target: { value: 'ticket sign' } })
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['PROJ-7 Sign inTicket', 'PROJ-8 Sign outTicket'])
    fireEvent.keyDown(input, { key: 'ArrowDown' })
    fireEvent.keyDown(input, { key: 'ArrowUp' })
    expect(screen.getAllByRole('option')[0]).toHaveAttribute('aria-selected', 'true')
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(ticket).toHaveBeenCalledOnce()
    expect(onClose).toHaveBeenCalledOnce()

    fireEvent.keyDown(input, { key: 'Escape' })
    expect(onClose).toHaveBeenCalledTimes(2)
    expect(board).not.toHaveBeenCalled()
  })
})
