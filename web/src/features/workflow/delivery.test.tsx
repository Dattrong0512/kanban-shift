import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Delivery, WorkflowCard } from '../../lib/workflow'
import { Board } from '../board/Board'
import { DeliveryPanel } from './DeliveryPanel'

const url = '/api/tickets/t1/workflow/delivery'
const delivery: Delivery = {
  status: 'uncommitted',
  workspacePath: 'C:/wt/PROJ-1',
  branch: 'PROJ-1-sign-in',
  files: [{ path: 'login.ts', kind: 'unstaged' }, { path: 'notes.txt', kind: 'untracked' }],
  upstream: null,
  commitsToPush: 0,
  pushCommand: 'git push -u origin PROJ-1-sign-in',
  secretWarnings: [],
  pushProblem: null,
  stepRunning: false,
  commitMessage: 'PROJ-1: Sign in\n\nAdd a login form.',
  prDescription: '## PROJ-1: Sign in\n\n### Tests\n\nLatest run: **passed**',
}

function setup(current: Delivery, response?: unknown, status = 200) {
  const posts: { url: string; body: unknown }[] = []
  vi.stubGlobal('fetch', vi.fn(async (path: string, init: RequestInit) => {
    if (init.method === 'POST') {
      posts.push({ url: path, body: JSON.parse(String(init.body)) })
      return Response.json(response, { status })
    }

    expect(path).toBe(url)
    return Response.json(current)
  }))
  render(<DeliveryPanel ticketId="t1" refreshKey="1" />)
  return posts
}

afterEach(() => vi.unstubAllGlobals())

describe('Git delivery', () => {
  it('commits only checked paths with the edited message and refreshes the file list', async () => {
    const posts = setup(delivery, { delivery: { ...delivery, files: [delivery.files[1]] }, sha: 'abcdef1234', output: '' })
    const message = await screen.findByRole('textbox', { name: 'Commit message' })
    expect(message).toHaveValue(delivery.commitMessage)
    expect(screen.getByRole('checkbox', { name: /login.ts/ })).toBeChecked()
    fireEvent.click(screen.getByRole('checkbox', { name: /notes.txt/ }))
    fireEvent.change(message, { target: { value: 'PROJ-1: Add login' } })
    fireEvent.click(screen.getByRole('button', { name: 'Commit 1 file' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Committed abcdef1')
    expect(posts).toEqual([{ url: url + '/commit', body: { message: 'PROJ-1: Add login', paths: ['login.ts'] } }])
    expect(screen.queryByRole('checkbox', { name: /login.ts/ })).not.toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: /notes.txt/ })).toBeChecked()
  })

  it('shows the hook output and keeps the message for retry', async () => {
    setup(delivery, { code: 'commit_failed', error: 'Commit failed', detail: 'lint says no' }, 409)
    const message = await screen.findByRole('textbox', { name: 'Commit message' })
    fireEvent.change(message, { target: { value: 'My edit' } })
    fireEvent.click(screen.getByRole('button', { name: 'Commit 2 files' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('lint says no')
    expect(message).toHaveValue('My edit')
  })

  it('requires explicit acknowledgement before pushing commits with secret warnings', async () => {
    const preview = { ...delivery, upstream: 'origin/PROJ-1-sign-in', pushCommand: 'git push', commitsToPush: 1, secretWarnings: ['Review login.ts'] }
    const posts = setup(preview, { delivery: { ...preview, commitsToPush: 0, secretWarnings: [] }, sha: null, output: '' })
    const push = await screen.findByRole('button', { name: 'Push' })
    expect(push).toBeDisabled()
    expect(screen.getByRole('alert')).toHaveTextContent('Review login.ts')
    fireEvent.click(screen.getByRole('checkbox', { name: /I reviewed/ }))
    expect(push).toBeEnabled()
    fireEvent.click(push)

    expect(await screen.findByRole('status')).toHaveTextContent('Pushed PROJ-1-sign-in')
    expect(posts).toEqual([{ url: url + '/push', body: { acknowledgeSecrets: true } }])
    expect(push).toBeDisabled()
  })

  it('requires review again after a new commit changes the outgoing warnings', async () => {
    const preview = { ...delivery, commitsToPush: 1, secretWarnings: ['Review config.txt'] }
    setup(preview, { delivery: { ...preview, files: [], commitsToPush: 2, secretWarnings: ['Review login.ts'] }, sha: 'abcdef1234', output: '' })
    const publish = await screen.findByRole('button', { name: 'Publish branch' })
    fireEvent.click(screen.getByRole('checkbox', { name: /I reviewed/ }))
    expect(publish).toBeEnabled()
    fireEvent.click(screen.getByRole('button', { name: 'Commit 2 files' }))

    expect(await screen.findByText('Review login.ts')).toBeInTheDocument()
    expect(publish).toBeDisabled()
  })

  it('allows copying the PR Markdown while a step blocks commit and publish', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    vi.stubGlobal('navigator', { clipboard: { writeText } })
    const posts = setup({ ...delivery, commitsToPush: 1, stepRunning: true })
    expect(await screen.findByRole('button', { name: 'Commit 2 files' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Publish branch' })).toBeDisabled()
    fireEvent.click(screen.getByRole('button', { name: 'Copy PR description' }))

    expect(await screen.findByRole('status')).toHaveTextContent('PR description copied')
    expect(writeText).toHaveBeenCalledWith(delivery.prDescription)
    expect(posts).toEqual([])
  })

  it('never renders "Commit 0 files": no files hides Commit, and unchecking every file hides it too', async () => {
    setup(delivery)
    const login = await screen.findByRole('checkbox', { name: /login.ts/ })
    fireEvent.click(login)
    fireEvent.click(screen.getByRole('checkbox', { name: /notes.txt/ }))
    expect(screen.queryByRole('button', { name: /^Commit/ })).not.toBeInTheDocument()
    expect(screen.getByText('Select at least one file to commit.')).toBeInTheDocument()
    fireEvent.click(login)
    expect(screen.getByRole('button', { name: 'Commit 1 file' })).toBeInTheDocument()
  })

  it('shows no Commit button when the workspace is clean', async () => {
    setup({ ...delivery, status: 'committed', files: [] })
    expect(await screen.findByText('No uncommitted changes.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Commit/ })).not.toBeInTheDocument()
  })

  it('shows Pushed only on the Done card', () => {
    const ticket = {
      id: 't1', issueKey: 'PROJ-1', title: 'Sign in', type: null, priority: null, labels: [], jiraStatus: null,
      column: 'done', substate: 'idle', version: 1, acCount: 1, acFound: true, lastActivityAt: 1,
    }
    const card: WorkflowCard = {
      ticketId: 't1', column: 'done', substate: 'idle', reason: null, revision: 1, branch: delivery.branch,
      codeProvider: 'claudeCode', lastTest: 'passed', lastCodeReview: 'passed', updatedAt: 1, delivery: 'pushed',
    }
    const workflows = new Map<string, WorkflowCard>([['t1', card], ['t2', { ...card, ticketId: 't2', column: 'implement' }]])
    render(<Board tickets={[ticket, { ...ticket, id: 't2', issueKey: 'PROJ-2', column: 'implement' }]} workflows={workflows} />)

    expect(within(screen.getByRole('region', { name: 'Done' })).getByText('Pushed')).toBeInTheDocument()
    expect(screen.getAllByText('Pushed')).toHaveLength(1)
  })
})
