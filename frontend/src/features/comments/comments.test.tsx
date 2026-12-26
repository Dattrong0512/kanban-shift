import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CommentForm } from './CommentForm'
import { CommentList } from './CommentList'
import type { ReviewComment } from './commentsApi'

const SAMPLE_COMMENTS: ReviewComment[] = [
  {
    id: 'c1',
    path: 'src/a.ts',
    side: 'new',
    line: 10,
    endLine: 12,
    snippet: 'const x = 1',
    body: 'Rename this variable.',
    source: 'user',
    author: 'Alice',
    state: 'open',
    outdated: true,
    currentLine: null,
    createdAt: 1700000000000,
    sentAt: null,
  },
  {
    id: 'c2',
    path: 'src/b.ts',
    side: 'new',
    line: 4,
    endLine: 4,
    snippet: 'return null',
    body: 'Possible null return.',
    source: 'ai',
    author: 'Reviewer AI',
    state: 'open',
    outdated: false,
    currentLine: 4,
    createdAt: 1700000001000,
    sentAt: null,
  },
  {
    id: 'c3',
    path: 'src/a.ts',
    side: 'old',
    line: 2,
    endLine: 2,
    snippet: 'import x',
    body: 'Unused import.',
    source: 'remote',
    author: 'Bob',
    state: 'resolved',
    outdated: false,
    currentLine: 2,
    createdAt: 1700000002000,
    sentAt: null,
    remote: { threadId: 't1', url: 'https://github.com/org/repo/pull/1#r1', canResolve: true },
  },
]

afterEach(() => {
  vi.restoreAllMocks()
})

describe('CommentList', () => {
  it('shows loading, error, and empty states', () => {
    const { rerender } = render(<CommentList comments={[]} loading />)
    expect(screen.getByText('Loading comments…')).toBeVisible()

    const onRetry = vi.fn()
    rerender(<CommentList comments={[]} error="Network down" onRetry={onRetry} />)
    expect(screen.getByText('Network down')).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    expect(onRetry).toHaveBeenCalledTimes(1)

    rerender(<CommentList comments={[]} />)
    expect(screen.getByText('No review comments yet.')).toBeVisible()
  })

  it('groups by file, shows Outdated badge, filters by source, sends all with count, and fixes one with AI', async () => {
    const onSend = vi.fn().mockResolvedValue({ outcome: 'sent', count: 2 })
    render(<CommentList comments={SAMPLE_COMMENTS} onSend={onSend} />)

    expect(screen.getByRole('region', { name: 'Comments for src/a.ts' })).toBeVisible()
    expect(screen.getByRole('region', { name: 'Comments for src/b.ts' })).toBeVisible()
    expect(screen.getByText('Outdated')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Send all to agent (2)' })).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'AI' }))
    expect(screen.queryByText('Rename this variable.')).toBeNull()
    expect(screen.getByText('Possible null return.')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Fix with AI' }))
    await waitFor(() => expect(onSend).toHaveBeenCalledWith(['c2']))

    fireEvent.click(screen.getByRole('button', { name: 'All' }))
    fireEvent.click(screen.getByRole('button', { name: 'Send all to agent (2)' }))
    await waitFor(() => expect(onSend).toHaveBeenCalledWith())
    expect(await screen.findByText('Sent 2 comments to the agent.')).toBeVisible()
  })
})

describe('CommentForm', () => {
  it('validates empty body and submits trimmed comment', async () => {
    const onSubmit = vi.fn().mockResolvedValue(undefined)
    render(<CommentForm path="src/a.ts" line={5} side="new" onSubmit={onSubmit} />)

    fireEvent.click(screen.getByRole('button', { name: 'Add comment' }))
    expect(screen.getByText('Enter a comment before saving.')).toBeVisible()
    expect(onSubmit).not.toHaveBeenCalled()

    fireEvent.change(screen.getByLabelText('Comment'), { target: { value: '  Fix typo  ' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add comment' }))
    await waitFor(() => expect(onSubmit).toHaveBeenCalledWith('Fix typo'))
  })
})
