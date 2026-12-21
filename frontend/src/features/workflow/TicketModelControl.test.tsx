import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { TicketModelControl } from './TicketModelControl'
import type { WorkflowCard } from './workflowApi'

const updateTicketModelsMock = vi.fn()
const listProvidersMock = vi.fn()
const listAdditionalProvidersMock = vi.fn()

vi.mock('./workflowApi', async () => {
  const actual = await vi.importActual<typeof import('./workflowApi')>('./workflowApi')
  return {
    ...actual,
    updateTicketModels: (...args: unknown[]) => updateTicketModelsMock(...args),
  }
})

vi.mock('../providers/providerApi', async () => {
  const actual = await vi.importActual<typeof import('../providers/providerApi')>('../providers/providerApi')
  return {
    ...actual,
    listProviders: (...args: unknown[]) => listProvidersMock(...args),
    listAdditionalProviders: (...args: unknown[]) => listAdditionalProvidersMock(...args),
  }
})

const baseWorkflow: WorkflowCard = {
  ticketId: 't1',
  column: 'explain',
  substate: 'idle',
  reason: null,
  revision: 1,
  branch: 'SYNTH-1-models',
  codeProvider: 'claudeCode',
  codeModel: null,
  codeEffort: null,
  reviewProvider: null,
  reviewModel: null,
  reviewEffort: null,
  lastTest: null,
  lastCodeReview: null,
  updatedAt: 1,
}

describe('TicketModelControl', () => {
  beforeEach(() => {
    updateTicketModelsMock.mockReset()
    listProvidersMock.mockResolvedValue([
      {
        kind: 'claudeCode',
        displayName: 'Claude Code',
        installed: true,
        models: [
          { id: 'sonnet', displayName: 'Sonnet', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' },
          { id: 'opus', displayName: 'Opus', isDefault: false, efforts: ['high', 'max'], defaultEffort: 'high' },
        ],
        profiles: [],
        auth: { state: 'loggedIn', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
        executablePath: 'claude.exe',
        pathOverridden: false,
        version: '2.1.0',
        verifiedVersion: '2.1.0',
        versionVerified: true,
        loginCommand: '',
        installHint: '',
        sandboxStatus: null,
        detectedAt: 1,
      },
    ])
    listAdditionalProvidersMock.mockResolvedValue([])
  })

  it('shows default indicator when unset, saves custom model/effort, and resets to default', async () => {
    updateTicketModelsMock.mockResolvedValueOnce({
      ticketId: 't1',
      projectId: 'p1',
      column: 'explain',
      substate: 'idle',
      reason: null,
      detail: null,
      revision: 1,
      budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
      workspacePath: 'C:/wt/SYNTH-1',
      workspaceMode: 'worktree',
      branch: 'SYNTH-1-models',
      codeProvider: 'claudeCode',
      reviewProvider: null,
      codeModel: 'opus',
      codeEffort: 'high',
      reviewModel: null,
      reviewEffort: null,
      steps: [],
      acceptanceCriteria: null,
      plan: null,
      reviews: [],
      tests: [],
      allowedActions: ['runStep'],
    })

    const { rerender } = render(<TicketModelControl projectId="p1" ticketId="t1" workflow={baseWorkflow} />)
    const trigger = screen.getByRole('button', { name: 'Model · Default' })
    fireEvent.click(trigger)

    const codeModelSelect = await screen.findByLabelText('Model', { selector: '#toolbar-t1-code-model' })
    fireEvent.change(codeModelSelect, { target: { value: 'opus' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() =>
      expect(updateTicketModelsMock).toHaveBeenCalledWith('t1', {
        codeModel: 'opus',
        codeEffort: null,
        reviewModel: null,
        reviewEffort: null,
      }),
    )

    updateTicketModelsMock.mockResolvedValueOnce({
      ticketId: 't1',
      projectId: 'p1',
      column: 'explain',
      substate: 'idle',
      reason: null,
      detail: null,
      revision: 1,
      budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
      workspacePath: 'C:/wt/SYNTH-1',
      workspaceMode: 'worktree',
      branch: 'SYNTH-1-models',
      codeProvider: 'claudeCode',
      reviewProvider: null,
      codeModel: null,
      codeEffort: null,
      reviewModel: null,
      reviewEffort: null,
      steps: [],
      acceptanceCriteria: null,
      plan: null,
      reviews: [],
      tests: [],
      allowedActions: ['runStep'],
    })

    rerender(
      <TicketModelControl
        projectId="p1"
        ticketId="t1"
        workflow={{ ...baseWorkflow, codeModel: 'opus', codeEffort: 'high' }}
      />,
    )
    fireEvent.click(screen.getByRole('button', { name: /Model · Opus/i }))
    fireEvent.click(screen.getByRole('button', { name: 'Reset to default' }))

    await waitFor(() =>
      expect(updateTicketModelsMock).toHaveBeenLastCalledWith('t1', {
        codeModel: null,
        codeEffort: null,
        reviewModel: null,
        reviewEffort: null,
      }),
    )
  })
})
