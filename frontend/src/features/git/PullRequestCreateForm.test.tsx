import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from './checkoutApi'
import { PullRequestCreateForm } from './PullRequestCreateForm'

const TINY_PNG = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d])

function makeFile(bytes: Uint8Array, name: string, type: string): File {
  const copy = new Uint8Array(bytes.byteLength)
  copy.set(bytes)
  const file = new File([copy], name, { type })
  Object.defineProperty(file, 'arrayBuffer', {
    value: () => Promise.resolve(copy.buffer),
  })
  return file
}

function makePrepare(overrides: Partial<api.PullRequestPrepare> = {}): api.PullRequestPrepare {
  return {
    provider: 'github',
    host: 'github.com',
    repository: 'owner/repo',
    remoteName: 'origin',
    cliAvailable: true,
    cliHint: 'gh auth login',
    remoteError: null,
    sourceBranch: 'feature/ks-10',
    targetBranch: 'main',
    hasChanges: true,
    hasUpstream: false,
    upstream: null,
    ahead: 0,
    behind: 0,
    defaultCommitMessage: 'KS-10: Add PR view',
    defaultTitle: 'KS-10: Add PR view',
    defaultDescription: '## KS-10: Add PR view\n\n### Summary\n\nImplemented PR page.',
    evidence: [
      {
        id: 'ev-1',
        source: 'qa',
        runNumber: 2,
        name: 'home-screen.png',
        sizeBytes: 2048,
        contentType: 'image/png',
        previewUrl: '/api/tickets/t1/pull-request/evidence/ev-1',
      },
    ],
    targetBranches: ['main', 'develop'],
    ...overrides,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('PullRequestCreateForm', () => {
  it('prefills description, switches Write/Preview, attaches file and evidence images, and shows GitHub asset notice', async () => {
    render(
      <PullRequestCreateForm
        ticketId="t1"
        checkoutId="c1"
        prepare={makePrepare()}
        onCreated={vi.fn()}
      />,
    )

    expect(screen.getByLabelText('Commit message')).toHaveValue('KS-10: Add PR view')
    expect(screen.getByLabelText('Title')).toHaveValue('KS-10: Add PR view')
    expect(
      screen.getByText(
        'Images are uploaded to the branch kanbanshift-assets of owner/repo. Everyone who can see the repository can see them.',
      ),
    ).toBeVisible()

    // Preview renders Markdown safely.
    fireEvent.click(screen.getByRole('tab', { name: 'Preview' }))
    expect(screen.getByText('Implemented PR page.')).toBeVisible()
    fireEvent.click(screen.getByRole('tab', { name: 'Write' }))

    // Attach valid PNG via file input.
    const fileInput = screen.getByLabelText('Choose image files')
    fireEvent.change(fileInput, { target: { files: [makeFile(TINY_PNG, 'dialog.png', 'image/png')] } })
    expect(await screen.findByText('dialog.png')).toBeVisible()

    // Edit alt text.
    const altInput = screen.getByLabelText('Alt text for dialog.png')
    fireEvent.change(altInput, { target: { value: 'Create dialog screenshot' } })
    expect(altInput).toHaveValue('Create dialog screenshot')

    // Reject non-image spoofed as .png.
    fireEvent.change(fileInput, {
      target: { files: [makeFile(new TextEncoder().encode('not an image'), 'fake.png', 'image/png')] },
    })
    expect(await screen.findByRole('alert')).toHaveTextContent('not a PNG, JPEG, GIF or WebP image')

    // Open Add evidence and attach QA screenshot.
    fireEvent.click(screen.getByRole('button', { name: /Add evidence/ }))
    expect(screen.getByText('home-screen.png')).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Attach' }))
    expect(screen.getByLabelText('Alt text for home-screen.png')).toBeVisible()

    // Remove uploaded image.
    fireEvent.click(screen.getByRole('button', { name: 'Remove dialog.png' }))
    expect(screen.queryByText('dialog.png')).toBeNull()
  })

  it('keeps form data when upload fails, skips PR creation, and retries from the failed step', async () => {
    const onCreated = vi.fn()
    const runStep = vi.spyOn(api, 'runPullRequestStep')

    runStep
      .mockResolvedValueOnce({ step: 'track', status: 'done', ahead: 0, behind: 0, diverged: false, secretScanFailed: false })
      .mockResolvedValueOnce({ step: 'sync', status: 'done', ahead: 0, behind: 0, diverged: false, secretScanFailed: false })
      .mockResolvedValueOnce({ step: 'push', status: 'done', ahead: 0, behind: 0, diverged: false, secretScanFailed: false })
      .mockResolvedValueOnce({
        step: 'upload',
        status: 'failed',
        error: 'Upload failed (500)',
        errorCode: 'image_upload_failed',
        ahead: 0,
        behind: 0,
        diverged: false,
        secretScanFailed: false,
      })

    render(
      <PullRequestCreateForm
        ticketId="t1"
        checkoutId="c1"
        prepare={makePrepare({ hasChanges: false })}
        onCreated={onCreated}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /Add evidence/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Attach' }))
    fireEvent.click(screen.getByRole('button', { name: 'Create pull request' }))

    expect(await screen.findByText('Upload failed (500)')).toBeVisible()
    expect(onCreated).not.toHaveBeenCalled()
    expect(runStep.mock.calls.map((c) => c[1])).toEqual(['track', 'sync', 'push', 'upload'])
    // Form kept title and attached image.
    expect(screen.getByLabelText('Title')).toHaveValue('KS-10: Add PR view')
    expect(screen.getByLabelText('Alt text for home-screen.png')).toBeVisible()

    // Retry continues right at 'upload', then 'create'.
    const createdSnapshot: api.PullRequestSnapshot = {
      provider: 'github',
      host: 'github.com',
      repository: 'owner/repo',
      branch: 'feature/ks-10',
      number: 99,
      state: 'Open',
      checks: 'Pending',
    }
    runStep
      .mockResolvedValueOnce({
        step: 'upload',
        status: 'done',
        ahead: 0,
        behind: 0,
        diverged: false,
        secretScanFailed: false,
        uploadedImages: [{ fileName: 'home-screen.png', alt: 'home-screen', url: 'https://github.com/owner/repo/blob/sha/img.png?raw=true', markdown: '![home-screen](https://github.com/owner/repo/blob/sha/img.png?raw=true)' }],
      })
      .mockResolvedValueOnce({
        step: 'create',
        status: 'done',
        ahead: 0,
        behind: 0,
        diverged: false,
        secretScanFailed: false,
        snapshot: createdSnapshot,
      })

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(createdSnapshot))
    expect(runStep.mock.calls.slice(4).map((c) => c[1])).toEqual(['upload', 'create'])
  })

  it('offers existing update and merge actions when sync detects a diverged branch and uses GitLab label for GitLab remotes', async () => {
    const onUpdateFromBase = vi.fn()
    const onOpenMerge = vi.fn()

    vi.spyOn(api, 'runPullRequestStep')
      .mockResolvedValueOnce({ step: 'track', status: 'done', ahead: 0, behind: 0, diverged: false, secretScanFailed: false })
      .mockResolvedValueOnce({
        step: 'sync',
        status: 'failed',
        error: 'Branch diverged.',
        errorCode: 'branch_diverged',
        ahead: 2,
        behind: 1,
        diverged: true,
        secretScanFailed: false,
      })

    render(
      <PullRequestCreateForm
        ticketId="t1"
        checkoutId="c1"
        prepare={makePrepare({
          provider: 'gitlab',
          host: 'gitlab.com',
          cliHint: 'glab auth login --hostname gitlab.com',
          hasChanges: false,
        })}
        onCreated={vi.fn()}
        onUpdateFromBase={onUpdateFromBase}
        onOpenMerge={onOpenMerge}
      />,
    )

    // No GitHub asset branch notice on GitLab.
    expect(screen.queryByText(/kanbanshift-assets/)).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: 'Create merge request' }))
    expect(await screen.findByText('Branch diverged.')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Update from base' }))
    fireEvent.click(screen.getByRole('button', { name: 'Merge into…' }))
    expect(onUpdateFromBase).toHaveBeenCalledOnce()
    expect(onOpenMerge).toHaveBeenCalledOnce()
  })
})
