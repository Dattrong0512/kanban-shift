import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { resolveCardStatus, resolveReason } from '../board/cardMeta'
import { NeedsInputSection } from './NeedsInputSection'
import type { Workflow, WorkflowCard } from './workflowApi'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

function makeWorkflow(over: Partial<Workflow> = {}): Workflow {
  return {
    ticketId: 't1',
    projectId: 'p1',
    column: 'codeReview',
    substate: 'awaitingUser',
    reason: 'formalDecision',
    detail: 'Z3 found a case that breaks a rule: Lock after failures.',
    revision: 1,
    budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
    workspacePath: 'C:/wt/t1',
    workspaceMode: 'worktree',
    branch: 'PROJ-1',
    codeProvider: 'claudeCode',
    reviewProvider: 'claudeCode',
    steps: [],
    acceptanceCriteria: null,
    plan: null,
    reviews: [],
    tests: [],
    allowedActions: ['changeCode', 'waiveFormal'],
    ...over,
  }
}

describe('Formal verification in NeedsInputSection', () => {
  it('shows spinner message while Z3 checks rules for formalRunning', () => {
    render(
      <NeedsInputSection
        ticketId="t1"
        projectId="p1"
        workflow={makeWorkflow({ substate: 'idle', reason: 'formalRunning', detail: null, allowedActions: [] })}
        busy={false}
        startFormOpen={false}
        reconnectBanner={null}
        acFormId="ac"
        answerFormId="ans"
        onStart={async () => false}
        onCancelStart={() => undefined}
        onConfirmAc={async () => false}
        onAnswerReview={async () => false}
        onRework={async () => false}
      />,
    )

    expect(screen.getByRole('status')).toHaveTextContent('Code review passed. Z3 checks the rules.')
    expect(screen.queryByRole('button', { name: 'Not applicable…' })).not.toBeInTheDocument()
  })

  it('shows formalDecision detail and wires Open Verification, Check again, Change code, and Not applicable waive form', async () => {
    const onOpenVerification = vi.fn()
    const onRework = vi.fn(async () => true)
    const onWaiveFormal = vi.fn(async () => true)
    const onFormalStarted = vi.fn()
    const fetchMock = vi.fn(() => Promise.resolve(json({ solverFound: true, solverVersion: '4.15', automatic: false, state: 'running', run: null })))
    vi.stubGlobal('fetch', fetchMock)

    render(
      <NeedsInputSection
        ticketId="t1"
        projectId="p1"
        workflow={makeWorkflow()}
        busy={false}
        startFormOpen={false}
        reconnectBanner={null}
        acFormId="ac"
        answerFormId="ans"
        onStart={async () => false}
        onCancelStart={() => undefined}
        onConfirmAc={async () => false}
        onAnswerReview={async () => false}
        onRework={onRework}
        onOpenVerification={onOpenVerification}
        onWaiveFormal={onWaiveFormal}
        onFormalStarted={onFormalStarted}
      />,
    )

    expect(screen.getByText('Z3 found a case that breaks a rule: Lock after failures.')).toBeInTheDocument()

    // Open Verification
    fireEvent.click(screen.getByRole('button', { name: 'Open Verification' }))
    expect(onOpenVerification).toHaveBeenCalledTimes(1)

    // Check again -> POST /api/tickets/t1/formal/run
    fireEvent.click(screen.getByRole('button', { name: 'Check again' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/tickets/t1/formal/run', expect.objectContaining({ method: 'POST' })))
    expect(onFormalStarted).toHaveBeenCalledTimes(1)

    // Change code
    fireEvent.click(screen.getByRole('button', { name: 'Change code' }))
    fireEvent.change(screen.getByLabelText('What should change in the code?'), { target: { value: 'Lock after 3 failures.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send to agent' }))
    await waitFor(() => expect(onRework).toHaveBeenCalledWith(false, 'Lock after 3 failures.'))

    // Not applicable… requires a non-empty reason (1 to 1000 characters)
    fireEvent.click(screen.getByRole('button', { name: 'Not applicable…' }))
    fireEvent.click(screen.getByRole('button', { name: 'Confirm not applicable' }))
    expect(screen.getByText('Write why formal verification does not apply.')).toBeInTheDocument()
    expect(onWaiveFormal).not.toHaveBeenCalled()

    fireEvent.change(screen.getByLabelText('Why formal verification does not apply'), { target: { value: 'Only UI copy changed.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Confirm not applicable' }))
    await waitFor(() => expect(onWaiveFormal).toHaveBeenCalledWith('Only UI copy changed.'))
  })

  it('hides Not applicable action when waiveFormal is not in allowedActions', () => {
    render(
      <NeedsInputSection
        ticketId="t1"
        projectId="p1"
        workflow={makeWorkflow({ allowedActions: ['changeCode'] })}
        busy={false}
        startFormOpen={false}
        reconnectBanner={null}
        acFormId="ac"
        answerFormId="ans"
        onStart={async () => false}
        onCancelStart={() => undefined}
        onConfirmAc={async () => false}
        onAnswerReview={async () => false}
        onRework={async () => false}
      />,
    )

    expect(screen.queryByRole('button', { name: 'Not applicable…' })).not.toBeInTheDocument()
  })

  it('maps formalRunning and formalDecision board card texts', () => {
    expect(resolveReason('formalRunning')).toBe('Checking rules')
    expect(resolveReason('formalDecision')).toBe('Formal verification')

    const card = { column: 'codeReview', substate: 'idle', reason: 'formalRunning' } as unknown as WorkflowCard
    expect(resolveCardStatus('codeReview', 'idle', card, resolveReason('formalRunning'), null)).toMatchObject({
      tone: 'running',
      label: 'Checking rules',
      live: true,
    })
  })
})
