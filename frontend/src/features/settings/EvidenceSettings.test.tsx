import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { EvidenceSettings } from './EvidenceSettings'
import { formatBytes, type EvidenceEntry, type EvidenceOverview } from './evidenceApi'

const MB = 1024 * 1024

function entry(overrides: Partial<EvidenceEntry>): EvidenceEntry {
  return {
    key: 't1/r1',
    files: 24,
    sizeBytes: 63 * MB,
    kind: 'test',
    ticketId: 't1',
    issueKey: 'SHOP-1',
    projectId: 'p1',
    projectName: 'shop-api',
    runNumber: 5,
    result: 'failed',
    startedAt: 5,
    running: false,
    links: 0,
    ...overrides,
  }
}

const ENTRIES = [
  entry({}),
  entry({ key: 't2/r2', issueKey: 'DOCS-2', projectId: 'p2', projectName: 'docs-site', runNumber: 1, result: 'passed', files: 2, sizeBytes: 200 * MB }),
  entry({ key: 't2/r3', issueKey: 'DOCS-2', projectId: 'p2', projectName: 'docs-site', runNumber: 2, result: 'running', running: true, files: 1, sizeBytes: 1 }),
  { key: 'old/run', files: 1, sizeBytes: 10, running: false, links: 0 },
]

function stubFetch(overview: Partial<EvidenceOverview> = {}, responses: Record<string, { status?: number; body: unknown }> = {}) {
  const data: EvidenceOverview = {
    totalBytes: 1.24 * 1024 * MB,
    totalFiles: 352,
    entries: ENTRIES,
    settings: { warnBytes: 2 * 1024 * MB },
    ...overview,
  }
  const calls: { url: string; method: string; body: unknown }[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init: RequestInit) => {
      calls.push({ url, method: init.method ?? 'GET', body: init.body ? JSON.parse(init.body as string) : null })
      const found = Object.entries(responses).find(([part]) => url.includes(part))?.[1]
      return Promise.resolve(new Response(JSON.stringify(found ? found.body : data), { status: found?.status ?? 200 }))
    }),
  )
  return calls
}

afterEach(() => vi.unstubAllGlobals())

describe('EvidenceSettings', () => {
  it('shows the total and one row per run', async () => {
    stubFetch({ entries: ENTRIES })
    render(<EvidenceSettings />)

    expect(await screen.findByText('Total storage: 1.24 GB · 4 runs · 352 files')).toBeInTheDocument()
    const row = screen.getByRole('checkbox', { name: 'Select SHOP-1 #5' }).closest('tr')!
    expect(within(row).getByText('24 files')).toBeInTheDocument()
    expect(within(row).getByText('63 MB')).toBeInTheDocument()
    expect(within(row).getByText('Failed')).toBeInTheDocument()
    expect(screen.getByText('Unknown files')).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: 'Select DOCS-2 #2' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Delete evidence of DOCS-2 #2' })).toBeDisabled()
  })

  it('deletes only after a confirmation that names the files and the size', async () => {
    const calls = stubFetch({}, { '/delete': { body: { deletedFiles: 26, deletedBytes: 263 * MB, failures: [] } } })
    render(<EvidenceSettings />)

    fireEvent.click(await screen.findByRole('checkbox', { name: 'Select SHOP-1 #5' }))
    fireEvent.click(screen.getByRole('checkbox', { name: 'Select DOCS-2 #1' }))
    fireEvent.click(screen.getByRole('button', { name: 'Delete 2 runs' }))
    const dialog = screen.getByRole('alertdialog', { name: 'Delete 26 files (263 MB)?' })
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus()
    expect(calls.filter((c) => c.method === 'POST')).toHaveLength(0)

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }))

    expect(await screen.findByText('Deleted 26 files (263 MB).')).toBeInTheDocument()
    expect(calls.find((c) => c.method === 'POST')).toMatchObject({
      url: '/api/evidence/delete',
      body: { keys: ['t1/r1', 't2/r2'], files: 26, sizeBytes: 263 * MB },
    })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
  })

  it('filters by project and result, sorts by size and never deletes hidden rows', async () => {
    stubFetch()
    render(<EvidenceSettings />)
    fireEvent.click(await screen.findByRole('checkbox', { name: 'Select all shown runs' }))
    expect(screen.getByRole('button', { name: 'Delete 3 runs' })).toBeEnabled()

    fireEvent.click(screen.getByRole('button', { name: 'Project: All projects' }))
    fireEvent.click(screen.getByRole('option', { name: 'docs-site' }))
    expect(screen.queryByRole('checkbox', { name: 'Select SHOP-1 #5' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Delete 1 run' })).toBeEnabled()

    fireEvent.click(screen.getByRole('button', { name: 'Project: docs-site' }))
    fireEvent.click(screen.getByRole('option', { name: 'All projects' }))
    fireEvent.click(screen.getByRole('button', { name: 'Result: All results' }))
    fireEvent.click(screen.getByRole('option', { name: 'Failed' }))
    expect(screen.getAllByRole('row')).toHaveLength(2)

    fireEvent.click(screen.getByRole('button', { name: 'Result: Failed' }))
    fireEvent.click(screen.getByRole('option', { name: 'All results' }))
    fireEvent.click(screen.getByRole('button', { name: 'Size' }))
    expect(screen.getByRole('columnheader', { name: 'Size' })).toHaveAttribute('aria-sort', 'descending')
    expect(within(screen.getAllByRole('row')[1]!).getByText('200 MB')).toBeInTheDocument()
  })

  it('reports files that could not be deleted', async () => {
    stubFetch({}, { '/delete': { body: { deletedFiles: 23, deletedBytes: 5, failures: [{ key: 't1/r1', files: 1, reason: 'Another program has the file open.' }] } } })
    render(<EvidenceSettings />)
    fireEvent.click(await screen.findByRole('button', { name: 'Delete evidence of SHOP-1 #5' }))
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('1 item could not be deleted. Another program has the file open.')
  })

  it('warns above the limit and confirms a rule that deletes files now', async () => {
    const calls = stubFetch(
      { totalBytes: 3 * 1024 * MB },
      { 'retention-preview': { body: { runs: 4, files: 9, sizeBytes: 12 * MB } }, '/settings': { body: { warnBytes: 2 * 1024 * MB, keepRuns: 3 } } },
    )
    render(<EvidenceSettings />)
    expect(await screen.findByText(/Evidence uses more than 2 GB/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('checkbox', { name: 'Keep only the latest runs of each ticket' }))
    fireEvent.change(screen.getByLabelText('Runs to keep'), { target: { value: '0' } })
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
    fireEvent.change(screen.getByLabelText('Runs to keep'), { target: { value: '3' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    const dialog = await screen.findByRole('alertdialog', { name: 'Delete 9 files (12 MB)?' })
    expect(calls.some((c) => c.method === 'PUT')).toBe(false)
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }))

    await waitFor(() =>
      expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({ warnBytes: 2 * 1024 * MB, keepRuns: 3, files: 9, sizeBytes: 12 * MB }),
    )
  })

  it('formats sizes', () => {
    expect([0, 1023, 1024, 1.5 * MB, 63.4 * MB, 1.239 * 1024 * MB].map(formatBytes)).toEqual(['0 B', '1023 B', '1 KB', '1.5 MB', '63.4 MB', '1.24 GB'])
  })
})
