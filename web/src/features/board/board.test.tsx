import { fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { TicketCard } from '../../lib/jira'
import { moveTargets, type WorkflowCard } from '../../lib/workflow'
import { Board, relativeTime } from './Board'

const ticket = (over: Partial<TicketCard> = {}): TicketCard => ({
  id: 't1',
  issueKey: 'PROJ-1',
  title: 'Sign in',
  type: 'Bug',
  priority: 'High',
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 2,
  acFound: true,
  lastActivityAt: Date.now(),
  ...over,
})

const card = (over: Partial<WorkflowCard> = {}): WorkflowCard => ({
  ticketId: 't1',
  column: 'codeReview',
  substate: 'blocked',
  reason: 'testEvidenceStale',
  revision: 1,
  branch: 'PROJ-1-sign-in',
  codeProvider: 'claudeCode',
  lastTest: 'passed',
  lastCodeReview: 'stale',
  updatedAt: Date.now(),
  ...over,
})

describe('Board', () => {
  it('shows the workflow on the card: status with text, branch, agent, tests, review and the blocking reason', () => {
    render(<Board tickets={[ticket()]} workflows={new Map([['t1', card()]])} />)

    const column = screen.getByRole('region', { name: 'Code Review' })
    expect(column).toHaveTextContent('PROJ-1')
    expect(column).toHaveTextContent('Blocked')
    expect(column).toHaveTextContent('Tests out of date')
    expect(column).toHaveTextContent('PROJ-1-sign-in')
    expect(column).toHaveTextContent('Claude')
    expect(column).toHaveTextContent('Review stale')
    expect(within(column).getByLabelText('Bug')).toBeInTheDocument()
    expect(within(column).getByLabelText('Priority High')).toBeInTheDocument()
  })

  it('shows Waiting and why when a running step waits for a slot or its workspace', () => {
    const waiting = card({
      column: 'testing',
      substate: 'running',
      reason: null,
      waiting: 'workspaceBusy',
      waitingDetail: 'Waiting for the workspace: an agent session is writing in it.',
    })
    render(<Board tickets={[ticket()]} workflows={new Map([['t1', waiting]])} />)

    const column = screen.getByRole('region', { name: 'Testing' })
    expect(column).toHaveTextContent('Waiting')
    expect(column).not.toHaveTextContent('Running')
    expect(column).toHaveTextContent('an agent session is writing in it')
    expect(within(column).getByRole('button', { name: /PROJ-1 Sign in, Testing, waiting/ })).toBeInTheDocument()
  })

  it('moves a card with the Move to menu instead of dragging, and opens the chat with Enter', () => {
    const onMove = vi.fn()
    const onOpenChat = vi.fn()
    render(<Board tickets={[ticket()]} workflows={new Map([['t1', card()]])} onMove={onMove} onOpenChat={onOpenChat} />)

    fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-1 to…' }))
    const menu = screen.getByRole('menu', { name: 'Move PROJ-1 to' })
    expect(within(menu).getAllByRole('menuitem').map((m) => m.textContent)).toEqual([
      'Backlog',
      'Explain',
      'Plan',
      'Plan Review',
      'Implement',
      'Testing (run tests)',
    ])
    fireEvent.click(within(menu).getByRole('menuitem', { name: 'Implement' }))
    expect(onMove).toHaveBeenCalledWith('t1', 'implement')

    fireEvent.keyDown(screen.getByRole('button', { name: /^PROJ-1 Sign in/ }), { key: 'Enter' })
    expect(onOpenChat).toHaveBeenCalledWith('t1')
  })

  it('moves focus between cards with J and K in column order', () => {
    render(
      <Board
        tickets={[ticket({ id: 'a', issueKey: 'A-1', title: 'Later' }), ticket({ id: 'b', issueKey: 'B-1', title: 'Earlier' })]}
        workflows={new Map([['a', card({ ticketId: 'a', column: 'done', substate: 'idle', reason: null })]])}
      />,
    )

    fireEvent.keyDown(window, { key: 'j' })
    expect(document.activeElement).toHaveAccessibleName(/^B-1 Earlier/)
    fireEvent.keyDown(window, { key: 'j' })
    expect(document.activeElement).toHaveAccessibleName(/^A-1 Later/)
    fireEvent.keyDown(window, { key: 'k' })
    expect(document.activeElement).toHaveAccessibleName(/^B-1 Earlier/)
  })

  it('offers only backward moves, plus Testing to re-run tests after Testing', () => {
    expect(moveTargets('plan', 'running')).toEqual(['backlog', 'explain'])
    expect(moveTargets('done', 'idle')).toEqual(['backlog', 'explain', 'plan', 'planReview', 'implement', 'testing'])
    expect(moveTargets('testing', 'running')).toEqual(['backlog', 'explain', 'plan', 'planReview', 'implement'])
    expect(relativeTime(0, 90_000)).toBe('2m ago')
  })
})
