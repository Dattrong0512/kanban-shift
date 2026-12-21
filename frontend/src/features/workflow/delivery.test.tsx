import { render, screen, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { WorkflowCard } from './workflowApi'
import { Board } from '../board/Board'

describe('Git delivery chip on Board', () => {
  it('shows Pushed only on the Done card', () => {
    const ticket = {
      id: 't1',
      issueKey: 'PROJ-1',
      title: 'Sign in',
      type: null,
      priority: null,
      labels: [],
      jiraStatus: null,
      column: 'done',
      substate: 'idle',
      version: 1,
      acCount: 1,
      acFound: true,
      lastActivityAt: 1,
    }
    const card: WorkflowCard = {
      ticketId: 't1',
      column: 'done',
      substate: 'idle',
      reason: null,
      revision: 1,
      branch: 'PROJ-1-sign-in',
      codeProvider: 'claudeCode',
      lastTest: 'passed',
      lastCodeReview: 'passed',
      updatedAt: 1,
      delivery: 'pushed',
    }
    const workflows = new Map<string, WorkflowCard>([
      ['t1', card],
      ['t2', { ...card, ticketId: 't2', column: 'implement' }],
    ])
    render(<Board tickets={[ticket, { ...ticket, id: 't2', issueKey: 'PROJ-2', column: 'implement' }]} workflows={workflows} />)

    expect(within(screen.getByRole('region', { name: 'Done' })).getByText('Pushed')).toBeInTheDocument()
    expect(screen.getAllByText('Pushed')).toHaveLength(1)
  })
})
