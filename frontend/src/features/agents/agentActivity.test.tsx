import { render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AgentActivityLog } from './AgentActivityLog'
import { buildActivity, type ActivityEvent } from './agentActivity'

const event = (seq: number, type: string, data: Record<string, unknown> = {}): ActivityEvent => ({ seq, type, data, at: seq * 1000 })

describe('buildActivity', () => {
  it('joins the thinking and splits it at every action', () => {
    const items = buildActivity([
      event(1, 'started', { model: 'm' }),
      event(2, 'reasoningDelta', { text: 'Look at ' }),
      event(3, 'reasoningDelta', { text: 'the login.' }),
      event(4, 'toolStarted', { callId: 'a', name: 'Read', actionType: { kind: 'fileRead', path: 'src/login.ts' } }),
      event(5, 'toolCompleted', { callId: 'a' }),
      event(6, 'reasoningDelta', { text: 'Now fix it.' }),
      event(7, 'delta', { text: '{' }),
      event(8, 'delta', { text: '}' }),
    ])
    expect(items.map((i) => [i.kind, i.detail, i.state])).toEqual([
      ['thinking', 'Look at the login.', 'done'],
      ['read', 'src/login.ts', 'done'],
      ['thinking', 'Now fix it.', 'done'],
      ['answer', null, 'running'],
    ])
  })

  it('matches parallel actions by their call and marks a failed one', () => {
    const items = buildActivity([
      event(1, 'toolStarted', { callId: 'a', name: 'Bash', actionType: { kind: 'commandRun', command: 'npm test' } }),
      event(2, 'toolStarted', { callId: 'b', name: 'Grep', actionType: { kind: 'search', query: 'login' } }),
      event(3, 'toolCompleted', { callId: 'a', isError: true }),
    ])
    expect(items.map((i) => i.state)).toEqual(['failed', 'running'])
  })

  it('names browser actions and passes notices on', () => {
    const items = buildActivity([
      event(1, 'toolStarted', { callId: 'a', name: 'mcp__kanbanshift__qa_open', input: { path: '/orders' }, actionType: { kind: 'mcpTool', server: 'kanbanshift', tool: 'qa_open' } }),
      event(2, 'notice', { text: 'The provider is busy. Trying again in 5 s.' }),
    ])
    expect(items.map((i) => [i.label, i.detail])).toEqual([
      ['Opens a page', '/orders'],
      ['The provider is busy. Trying again in 5 s.', null],
    ])
  })
})

describe('AgentActivityLog', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: 100_000 })
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('shows the time, the model and a long silence', () => {
    const items = buildActivity([event(61, 'toolStarted', { name: 'Read', actionType: { kind: 'fileRead', path: 'C:/work/app/src/features/login/Login.tsx' } })])
    render(<AgentActivityLog activity={{ items, model: 'gpt-5', lastAt: 70_000 }} startedAt={10_000} agent="Codex" />)
    expect(screen.getByText('1:30')).toBeVisible()
    expect(screen.getByText(/Codex · gpt-5/)).toBeVisible()
    const row = within(screen.getByRole('log')).getByRole('listitem')
    expect(row).toHaveTextContent('0:51')
    expect(row).toHaveTextContent('Reads …/features/login/Login.tsx')
    expect(screen.getByRole('status')).toHaveTextContent('Nothing new for 0:30.')
  })
})
