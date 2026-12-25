import * as workflow from '../workflow/workflowApi'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { LocalMerge, PullRequest } from './DeliveryDialogs'
import * as api from './checkoutApi'

const onResolution = vi.fn()

const checkout: api.GitCheckout = {
  id: 'folder', branch: 'release', path: 'C:/repo', name: 'repo', primary: true, holdsBase: false, headSha: '123',
  ticketId: 'T', ticketKey: 'T', locked: null, busy: null, missing: false,
}

afterEach(() => vi.restoreAllMocks())

function setup(conflicts: boolean) {
  vi.spyOn(api, 'checkoutBranches').mockResolvedValue({
    current: 'release', remote: [], local: ['release', 'a', 'b'].map((name) => ({
      name, isCurrent: name === 'release', upstream: null, ahead: 0, behind: 0,
      upstreamGone: false, worktreePath: null, committedAt: 0, subject: '',
    })),
  })
  vi.spyOn(api, 'compareBranches').mockResolvedValue({
    enabled: true, sourceSha: 'abc', token: 'reviewed', remote: false,
    preview: { sourceBranch: 'a', targetBranch: 'release', canMerge: !conflicts, hasConflicts: conflicts,
      alreadyUpToDate: false, targetDirty: false, aheadCommits: 1, behindCommits: 1, conflictingFiles: conflicts ? ['app.cs'] : [], previewToken: 'tips' },
  })
  const merge = vi.spyOn(api, 'mergeCurrent').mockRejectedValue(new Error('stale'))
  render(<LocalMerge project="P" checkout={checkout} ticket="T" clean onClose={vi.fn()} onMerged={vi.fn()} onResolution={onResolution} />)
  return merge
}

it('merges only the selected local branch after explicit confirmation', async () => {
  const merge = setup(false)
  fireEvent.click(await screen.findByRole('button', { name: 'a' }))
  expect(screen.queryByRole('button', { name: 'release' })).toBeNull()
  const confirm = await screen.findByRole('button', { name: 'Merge locally' })
  expect(merge).not.toHaveBeenCalled()
  fireEvent.click(confirm)
  await waitFor(() => expect(merge).toHaveBeenCalledWith('P', 'folder', 'a', 'reviewed'))
  await screen.findByRole('alert')
})

it('shows cross-ticket conflicts without merging', async () => {
  const merge = setup(true)
  fireEvent.click(await screen.findByRole('button', { name: 'a' }))
  expect(await screen.findByText('app.cs')).toBeVisible()
  expect(screen.getByRole('button', { name: 'Merge locally' })).toBeDisabled()
  expect(merge).not.toHaveBeenCalled()
})

it('starts a local conflict resolution only on request', async () => {
  setup(true)
  const next = { pendingMergeHead: 'abc' } as api.CheckoutState
  const start = vi.spyOn(api, 'startResolution').mockResolvedValue(next)
  fireEvent.click(await screen.findByRole('button', { name: 'a' }))
  const button = await screen.findByRole('button', { name: 'Start merge and resolve conflicts' })
  expect(start).not.toHaveBeenCalled()
  fireEvent.click(button)
  await waitFor(() => expect(onResolution).toHaveBeenCalledWith(next))
  expect(start).toHaveBeenCalledWith('P', 'folder', 'a', 'tips')
})

it('requires explicit confirmation to submit a PR', async () => {
  vi.spyOn(api, 'previewPr').mockResolvedValue({ repository: 'team/app', head: 'release', target: 'main', token: 'tips' })
  const create = vi.spyOn(api, 'createPr').mockResolvedValue({ url: 'https://github.com/team/app/pull/1' })
  render(<PullRequest project="P" checkout={checkout} onClose={vi.fn()} />)
  const button = await screen.findByRole('button', { name: 'Create on GitHub' })
  expect(create).not.toHaveBeenCalled()
  fireEvent.click(button)
  expect(await screen.findByRole('link')).toHaveAttribute('href', 'https://github.com/team/app/pull/1')
  expect(create).toHaveBeenCalledWith('P', 'folder', 'tips', 'release', '')
})

it('prepares a pending base merge only on request and sends the matching ticket for edits', async () => {
  const merge = setup(true)
  vi.mocked(api.compareBranches).mockResolvedValue({
    enabled: true, sourceSha: 'abc', token: 'base-tips', remote: true,
    preview: { sourceBranch: 'origin/main', targetBranch: 'release', canMerge: false, hasConflicts: true,
      alreadyUpToDate: false, targetDirty: false, aheadCommits: 1, behindCommits: 1, conflictingFiles: ['app.cs'] },
  })
  const active = { workspacePath: checkout.path, allowedActions: ['changeCode'] } as workflow.Workflow
  vi.spyOn(workflow, 'getWorkflow').mockResolvedValue(active)
  const action = vi.spyOn(workflow, 'workflowAction').mockResolvedValue(active)
  const prepare = vi.spyOn(api, 'prepareConflicts').mockResolvedValue({ prepared: true })
  fireEvent.click(screen.getByRole('button', { name: /Compare tracked base/ }))
  const resolve = await screen.findByRole('button', { name: /resolve with AI/ })
  expect(prepare).not.toHaveBeenCalled()
  fireEvent.click(resolve)
  await waitFor(() => expect(action).toHaveBeenCalledWith('T', 'changeCode', expect.stringContaining('Do not merge')))
  expect(prepare).toHaveBeenCalledWith('P', 'folder', 'base-tips', 'T')
  expect(merge).not.toHaveBeenCalled()
})
