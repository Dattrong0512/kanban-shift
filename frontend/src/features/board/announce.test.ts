import { describe, expect, it } from 'vitest'
import type { TicketCard } from '../jira/jiraApi'
import type { WorkflowCard } from '../workflow/workflowApi'
import { announcement } from './announce'

const card = (id: string, column: WorkflowCard['column'], substate: WorkflowCard['substate']): WorkflowCard => ({
  ticketId: id,
  column,
  substate,
  reason: null,
  revision: 1,
  branch: null,
  codeProvider: null,
  lastTest: null,
  lastCodeReview: null,
  updatedAt: 1,
})

const tickets = [{ id: 'a', issueKey: 'PROJ-1' }, { id: 'b', issueKey: 'PROJ-2' }] as TicketCard[]
const map = (...cards: WorkflowCard[]) => new Map(cards.map((c) => [c.ticketId, c]))

describe('announcement', () => {
  it('names the ticket that needs attention or is done, and stays silent otherwise', () => {
    const before = map(card('a', 'plan', 'running'), card('b', 'codeReview', 'running'))
    expect(announcement(new Map(), before, tickets)).toBeNull()
    expect(announcement(before, map(card('a', 'planReview', 'running'), card('b', 'codeReview', 'running')), tickets)).toBeNull()
    expect(announcement(before, map(card('a', 'plan', 'blocked'), card('b', 'done', 'idle')), tickets)).toBe('PROJ-1 is blocked. PROJ-2 is done.')
    expect(announcement(before, map(card('a', 'explain', 'awaitingUser'), card('b', 'codeReview', 'running')), tickets)).toBe('PROJ-1 needs you.')
  })
})
