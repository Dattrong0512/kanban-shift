import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProjectWorkflowSettings } from '../../workflow/workflowApi'
import { BuiltInHooks } from './BuiltInHooks'
import { TestWorkflowCard } from './TestWorkflowCard'

const HOOK = { name: 'protect-tests', event: 'BeforeTesting', description: 'Asks before changed tests run.' }

function stubSettings(failSave = false) {
  let stored: ProjectWorkflowSettings = { requirePlanApproval: true, evidenceMode: 'all', protectTests: true, autoFix: true }
  const saved: unknown[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((_input: string, init?: RequestInit) => {
      if (init?.method === 'PUT') {
        if (failSave) {
          return Promise.resolve(Response.json({ error: 'No.' }, { status: 500 }))
        }

        stored = JSON.parse(String(init.body)) as ProjectWorkflowSettings
        saved.push(stored)
      }

      return Promise.resolve(Response.json(stored))
    }),
  )
  return {
    saved,
    changeElsewhere: (change: Partial<ProjectWorkflowSettings>) => {
      stored = { ...stored, ...change }
    },
  }
}

describe('Test settings', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('saves one switch and keeps what another card changed', async () => {
    const { saved, changeElsewhere } = stubSettings()
    render(<TestWorkflowCard projectId="p1" />)
    const autoFix = screen.getByRole('checkbox', { name: /Fix failed tests automatically/ })
    await waitFor(() => expect(autoFix).toBeEnabled())
    changeElsewhere({ requirePlanApproval: false })
    fireEvent.click(autoFix)
    await waitFor(() => expect(saved).toEqual([{ requirePlanApproval: false, evidenceMode: 'all', protectTests: true, autoFix: false }]))
    await waitFor(() => expect(autoFix).not.toBeChecked())
  })

  it('saves which evidence to keep', async () => {
    const { saved } = stubSettings()
    render(<TestWorkflowCard projectId="p1" />)
    const mode = screen.getByRole('combobox', { name: 'Browser evidence' })
    await waitFor(() => expect(mode).toBeEnabled())
    fireEvent.change(mode, { target: { value: 'failures' } })
    await waitFor(() => expect(saved).toEqual([{ requirePlanApproval: true, evidenceMode: 'failures', protectTests: true, autoFix: true }]))
  })

  it('says when a change was not saved', async () => {
    stubSettings(true)
    render(<TestWorkflowCard projectId="p1" />)
    const protect = screen.getByRole('checkbox', { name: /Protect existing tests/ })
    await waitFor(() => expect(protect).toBeEnabled())
    fireEvent.click(protect)
    expect(await screen.findByRole('alert')).toHaveTextContent('No.')
    expect(protect).toBeChecked()
  })

  it('lists the built-in hook and switches it off for the project', async () => {
    const { saved } = stubSettings()
    render(<BuiltInHooks projectId="p1" hooks={[HOOK]} />)
    expect(screen.getByText('BeforeTesting')).toBeInTheDocument()
    const run = screen.getByRole('checkbox', { name: 'Run protect-tests' })
    await waitFor(() => expect(run).toBeEnabled())
    fireEvent.click(run)
    await waitFor(() => expect(saved).toEqual([{ requirePlanApproval: true, evidenceMode: 'all', protectTests: false, autoFix: true }]))
  })
})
