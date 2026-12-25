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
  ],
  profiles: [],
} as unknown as ProviderStatus

describe('ProjectTeamCard', () => {
  it('loads and saves the project default agent team via workflow-team endpoints', async () => {
    const saved: unknown[] = []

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

        if (method === 'GET' && url === '/api/projects/p1/workflow-team') {
          return Promise.resolve(
            json({
              implementation: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
              codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
            }),
          )
        }

        if (method === 'PUT' && url === '/api/projects/p1/workflow-team') {
          const body = JSON.parse(String(init?.body ?? '{}'))
          saved.push(body)
          return Promise.resolve(json(body))
        }

        return Promise.resolve(json({}))
      }),
    )

    render(<ProjectTeamCard projectId="p1" />)

    const section = screen.getByRole('region', { name: 'Default agent team' })
    const impl = within(section).getByRole('region', { name: 'Implementation' })
    await waitFor(() => expect(within(impl).getByRole('radio', { name: 'Single agent' })).toBeEnabled())

    fireEvent.click(within(impl).getByRole('radio', { name: 'Multi-agent' }))
    fireEvent.change(within(impl).getByLabelText('Workers maximum workers'), { target: { value: '3' } })
    expect(within(section).getByLabelText('Agent team summary')).toHaveTextContent('Up to 4 code agents1 reviewer')

    const saveBtn = within(section).getByRole('button', { name: 'Save team' })
    expect(saveBtn).toBeEnabled()
    fireEvent.click(saveBtn)

    expect(await within(section).findByText('Saved default agent team.')).toBeInTheDocument()
    expect(saved).toEqual([
      {
        implementation: { mode: 'multi', selection: 'auto', maxWorkers: 3, workers: [] },
        codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
      },
    ])
  })
})
