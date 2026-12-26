import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../../providers/providerApi'
import { ProjectTeamCard } from './ProjectTeamCard'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const codex = {
  kind: 'codex',
  displayName: 'Codex',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'gpt-5.2-codex', displayName: 'GPT-5.2-Codex', isDefault: true, efforts: ['low', 'medium', 'high', 'xhigh'], defaultEffort: 'medium' },
    { id: 'gpt-5.2-mini', displayName: 'GPT-5.2-Mini', isDefault: false, efforts: ['low', 'medium'], defaultEffort: 'medium' },
  ],
  profiles: [],
} as unknown as ProviderStatus

describe('ProjectTeamCard', () => {
  it('loads and saves the team, models and reasoning that new tickets start with', async () => {
    const saved: Record<string, unknown[]> = { team: [], defaults: [] }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(json([codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (method === 'PUT') {
          const body = JSON.parse(String(init?.body ?? '{}'))
          saved[url.endsWith('/workflow-team') ? 'team' : 'defaults']?.push(body)
          return Promise.resolve(json(body))
        }

        if (url === '/api/projects/p1/workflow-team') {
          return Promise.resolve(
            json({
              implementation: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
              codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
            }),
          )
        }

        if (url === '/api/projects/p1/workflow-defaults') {
          return Promise.resolve(json({ codeProvider: 'codex', codeModel: 'gpt-5.2-codex', codeEffort: 'xhigh' }))
        }

        return Promise.resolve(json({}))
      }),
    )

    render(<ProjectTeamCard projectId="p1" />)

    const section = screen.getByRole('region', { name: 'Default agents' })
    const impl = within(section).getByRole('region', { name: 'Implementation' })
    const review = within(section).getByRole('region', { name: 'Code Review' })
    await waitFor(() => expect(within(impl).getByRole('radio', { name: 'Single agent' })).toBeEnabled())
    expect(within(impl).getByRole('radio', { name: 'Extra High' })).toBeChecked()
    expect(within(review).getByRole('radio', { name: 'Medium' })).toBeChecked()
    expect(within(section).getByRole('button', { name: 'Save agents' })).toBeDisabled()

    // The other model has no Extra High, so the reasoning becomes Medium.
    fireEvent.change(within(impl).getByLabelText('Code agent model'), { target: { value: 'gpt-5.2-mini' } })
    expect(within(impl).getByRole('radio', { name: 'Medium' })).toBeChecked()
    fireEvent.click(within(review).getByRole('radio', { name: 'High' }))

    fireEvent.click(within(impl).getByRole('radio', { name: 'Multi-agent' }))
    fireEvent.change(within(impl).getByLabelText('Workers maximum workers'), { target: { value: '3' } })
    expect(within(section).getByLabelText('Agent team summary')).toHaveTextContent('Up to 4 code agents1 reviewer')

    fireEvent.click(within(section).getByRole('button', { name: 'Save agents' }))

    expect(await within(section).findByText('Saved the default agents.')).toBeInTheDocument()
    expect(saved.team).toEqual([
      {
        implementation: { mode: 'multi', selection: 'auto', maxWorkers: 3, workers: [] },
        codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
      },
    ])
    expect(saved.defaults).toEqual([
      {
        codeProvider: 'codex',
        codeProfileId: null,
        codeModel: 'gpt-5.2-mini',
        codeEffort: 'medium',
        reviewProvider: 'codex',
        reviewProfileId: null,
        reviewModel: null,
        reviewEffort: 'high',
      },
    ])
  })
})
