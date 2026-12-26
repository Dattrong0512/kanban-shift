import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CheckLog } from './CheckLog'
import { MergePanel } from './MergePanel'
import { PrEditForm } from './PrEditForm'
import { PrThreads } from './PrThreads'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('MergePanel', () => {
  it('blocks merge when requirements are unmet and lists reasons', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      jsonResponse({
        head: '1234567890abcdef',
        methods: ['squash', 'merge'],
        canMerge: false,
        url: 'https://github.com/org/repo/pull/5',
        requirements: [
          { key: 'checks', state: 'unmet', text: 'CI checks must pass.' },
          { key: 'approvals', state: 'unmet', text: 'One approval is required.' },
          { key: 'conflicts', state: 'met', text: 'No merge conflicts.' },
        ],
      }),
    )

    render(<MergePanel ticketId="t-1" checkoutId="c-1" />)
    expect(await screen.findByText('CI checks must pass.')).toBeVisible()
    expect(screen.getByText('One approval is required.')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Squash and merge' })).toBeDisabled()
    expect(screen.getByText('Cannot merge yet: 2 open requirements.')).toBeVisible()
  })

  it('confirms merge with commit SHA, chooses method, and handles 409 head_moved', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          head: 'abcdef1234567890',
          methods: ['merge', 'squash'],
          canMerge: true,
          url: null,
          requirements: [{ key: 'checks', state: 'met', text: 'Checks passed.' }],
        }),
      )
      .mockResolvedValueOnce(jsonResponse({ error: 'Head moved', code: 'head_moved' }, 409))
      .mockResolvedValueOnce(
        jsonResponse({
          head: '9999999888888888',
          methods: ['merge', 'squash'],
          canMerge: false,
          url: null,
          requirements: [{ key: 'head', state: 'unmet', text: 'Branch updated.' }],
        }),
      )

    render(<MergePanel ticketId="t-1" checkoutId="c-1" />)
    await screen.findByText('Checks passed.')

    fireEvent.click(screen.getByRole('radio', { name: 'Squash and merge' }))
    fireEvent.click(screen.getByRole('button', { name: 'Squash and merge' }))

    expect(await screen.findByText(/abcdef1234567890/)).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Confirm merge' }))

    expect(await screen.findByText(/moved to a new commit/)).toBeVisible()
    expect(fetchMock).toHaveBeenCalledTimes(3)
    expect(await screen.findByText('Branch updated.')).toBeVisible()
  })
})

describe('PrThreads', () => {
  it('lists threads, replies, and resolves', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input)
      if (url.includes('/reply') || url.includes('/resolve')) {
        return new Response(null, { status: 204 })
      }
      return jsonResponse({
        threads: [
          {
            id: 'th-1',
            path: 'src/a.ts',
            line: 7,
            side: 'new',
            resolved: false,
            outdated: true,
            url: 'https://github.com/org/repo/pull/1#discussion_r1',
            comments: [{ id: 'cm-1', author: 'Bob', body: 'Please rename.', createdAt: 1 }],
          },
        ],
      })
    })

    render(<PrThreads ticketId="t-1" checkoutId="c-1" />)
    expect(await screen.findByText('Please rename.')).toBeVisible()
    expect(screen.getByText('Outdated')).toBeVisible()

    fireEvent.change(screen.getByLabelText('Reply to thread on src/a.ts:7'), { target: { value: 'Done!' } })
    fireEvent.click(screen.getByRole('button', { name: 'Reply' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/reply'))).toBe(true))

    fireEvent.click(screen.getByRole('button', { name: 'Resolve' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/resolve'))).toBe(true))
  })
})

describe('CheckLog', () => {
  it('renders log, reruns failed jobs, and triggers Fix with AI', async () => {
    const onFixWithAi = vi.fn()
    vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(jsonResponse({ name: 'unit-tests', text: 'FAIL test.ts', truncated: true }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))

    render(<CheckLog ticketId="t-1" checkoutId="c-1" checkId="chk-1" onFixWithAi={onFixWithAi} />)
    expect(await screen.findByText('FAIL test.ts')).toBeVisible()
    expect(screen.getByText(/truncated/i)).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Re-run failed jobs' }))
    expect(await screen.findByText('Re-run requested for failed jobs.')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Fix with AI' }))
    expect(onFixWithAi).toHaveBeenCalledWith({ name: 'unit-tests', text: 'FAIL test.ts' })
  })
})

describe('PrEditForm', () => {
  it('submits updated PR fields', async () => {
    const onSaved = vi.fn()
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(new Response(null, { status: 204 }))

    render(
      <PrEditForm
        ticketId="t-1"
        checkoutId="c-1"
        initialTitle="Old title"
        initialBody="Old body"
        initialReviewers={['alice']}
        onSaved={onSaved}
      />,
    )

    fireEvent.change(screen.getByLabelText(/Title/), { target: { value: 'New title' } })
    fireEvent.change(screen.getByLabelText(/Reviewers/), { target: { value: 'alice, bob' } })
    fireEvent.click(screen.getByLabelText('Mark as draft'))
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }))

    await waitFor(() => expect(onSaved).toHaveBeenCalledTimes(1))
    const init = fetchMock.mock.calls[0]?.[1]
    expect(JSON.parse(String(init?.body))).toEqual({
      title: 'New title',
      body: 'Old body',
      reviewers: ['alice', 'bob'],
      draft: true,
      state: 'open',
    })
  })
})
