import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../locales/vi.json'
import type { AgentSummary } from '../features/agents/agentApi'
import { getAgentSummariesStore } from '../features/board/useAgentSummaries'
import type { TicketCard } from '../features/jira/jiraApi'
import { getTicketsStore } from '../features/tickets/useTickets'
import { changeLanguage, resetLanguageForTests } from '../lib/i18n'
import { IconRail } from './IconRail'

describe('IconRail', () => {
  beforeEach(() => {
    localStorage.clear()
    resetLanguageForTests()
    getTicketsStore('p1').setState((prev) => ({
      ...prev,
      tickets: [
        {
          id: 't1',
          issueKey: 'SHOP-1',
          title: 'Needs reply',
          type: 'Task',
          priority: null,
          labels: [],
          jiraStatus: 'To Do',
          column: 'plan',
          substate: 'awaitingUser',
          version: 1,
          acCount: 0,
          acFound: true,
          lastActivityAt: 1,
        } satisfies TicketCard,
      ],
    }))
    getAgentSummariesStore('p1').setState({
      summaries: new Map([
        ['t1', { ticketId: 't1', projectId: 'p1', needsUser: true, updatedAt: 1 } as AgentSummary],
      ]),
    })
  })

  afterEach(() => {
    getTicketsStore('p1').setState((prev) => ({ ...prev, tickets: [] }))
    getAgentSummariesStore('p1').setState({ summaries: new Map() })
    resetLanguageForTests()
  })

  it('renders localized primary destinations and switches aria-labels to Vietnamese live', async () => {
    const onSelectView = vi.fn()
    render(<IconRail view="chat" projectId="p1" onSelectView={onSelectView} onGoHome={vi.fn()} />)

    const nav = screen.getByRole('navigation', { name: 'Main' })
    expect(within(nav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board (1 needing attention)',
      'Agents',
      'Usage',
      'Settings',
    ])

    await act(async () => {
      await changeLanguage('vi')
    })

    const viNav = screen.getByRole('navigation', { name: viCatalog['nav.mainAria'] })
    expect(within(viNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      viCatalog['nav.chat'],
      viCatalog['nav.jira'],
      viCatalog['nav.attentionLabel'].replace('{label}', viCatalog['nav.board']).replace('{count}', '1'),
      viCatalog['nav.agents'],
      viCatalog['nav.usage'],
      viCatalog['nav.settings'],
    ])

    fireEvent.click(within(viNav).getByRole('button', { name: viCatalog['nav.settings'] }))
    expect(onSelectView).toHaveBeenCalledWith('settings')
  })
})
