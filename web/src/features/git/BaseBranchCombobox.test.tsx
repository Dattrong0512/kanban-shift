import { useState } from 'react'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { BranchList } from '../../lib/git'
import { BaseBranchCombobox, resolveRecommendedBase } from './BaseBranchCombobox'

const SAMPLE_BRANCHES: BranchList = {
  current: 'feature/active',
  defaultBase: 'origin/main',
  local: [
    { name: 'feature/active', isCurrent: true, upstream: null, ahead: 0, behind: 0, upstreamGone: false, worktreePath: null, committedAt: 2, subject: '' },
    { name: 'main', isCurrent: false, upstream: 'origin/main', ahead: 0, behind: 0, upstreamGone: false, worktreePath: null, committedAt: 1, subject: '' },
  ],
  remote: [
    { name: 'origin/main', remote: 'origin', shortName: 'main', hasLocal: true },
    { name: 'origin/develop', remote: 'origin', shortName: 'develop', hasLocal: false },
    { name: 'origin/release/v2', remote: 'origin', shortName: 'release/v2', hasLocal: false },
  ],
}

describe('BaseBranchCombobox', () => {
  it('opens pre-filled with the recommended base, groups under Recommended/Remote/Local, filters as you type, fetches, and resets', () => {
    const onFetch = vi.fn()

    function Harness() {
      const [value, setValue] = useState('origin/main')
      return (
        <BaseBranchCombobox
          id="base-test"
          value={value}
          recommendedBase="origin/main"
          branches={SAMPLE_BRANCHES}
          onChange={setValue}
          onFetch={onFetch}
        />
      )
    }

    render(<Harness />)

    const input = screen.getByRole('combobox', { name: 'Base branch' }) as HTMLInputElement
    expect(input.value).toBe('origin/main')
    expect(screen.getByText('Recommended')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Use recommended' })).not.toBeInTheDocument()

    // Focus opens grouped listbox under Recommended, Remote, and Local.
    fireEvent.focus(input)
    const listbox = screen.getByRole('listbox', { name: 'Base branch options' })
    const recommendedGroup = within(listbox).getByRole('group', { name: 'Recommended' })
    const remoteGroup = within(listbox).getByRole('group', { name: 'Remote' })
    const localGroup = within(listbox).getByRole('group', { name: 'Local' })

    expect(within(recommendedGroup).getByRole('option', { name: /origin\/main/ })).toBeInTheDocument()
    expect(within(remoteGroup).getByRole('option', { name: /origin\/develop/ })).toBeInTheDocument()
    expect(within(localGroup).getByRole('option', { name: /feature\/active/ })).toBeInTheDocument()

    // Typing filters options live.
    fireEvent.change(input, { target: { value: 'develop' } })
    expect(within(listbox).getByRole('option', { name: /origin\/develop/ })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: /origin\/release\/v2/ })).not.toBeInTheDocument()

    // Selecting a non-recommended branch shows "Use recommended" reset button.
    fireEvent.mouseDown(within(listbox).getByRole('option', { name: /origin\/develop/ }))
    expect(input.value).toBe('origin/develop')
    const resetButton = screen.getByRole('button', { name: 'Use recommended' })
    fireEvent.click(resetButton)
    expect(input.value).toBe('origin/main')

    // Inline Fetch branches triggers callback.
    fireEvent.click(screen.getByRole('button', { name: 'Fetch branches' }))
    expect(onFetch).toHaveBeenCalledOnce()
  })

  it('resolves recommended base priority: project default -> backend defaultBase -> origin/main -> main -> master', () => {
    expect(resolveRecommendedBase(SAMPLE_BRANCHES, 'origin/release/v2')).toBe('origin/release/v2')
    expect(resolveRecommendedBase(SAMPLE_BRANCHES)).toBe('origin/main')
    expect(
      resolveRecommendedBase({
        current: 'feat',
        local: [{ name: 'master', isCurrent: false, upstream: null, ahead: 0, behind: 0, upstreamGone: false, worktreePath: null, committedAt: 1, subject: '' }],
        remote: [],
      }),
    ).toBe('master')
    expect(
      resolveRecommendedBase({
        current: 'feat',
        local: [
          { name: 'master', isCurrent: false, upstream: null, ahead: 0, behind: 0, upstreamGone: false, worktreePath: null, committedAt: 1, subject: '' },
          { name: 'main', isCurrent: false, upstream: null, ahead: 0, behind: 0, upstreamGone: false, worktreePath: null, committedAt: 2, subject: '' },
        ],
        remote: [],
      }),
    ).toBe('main')
  })
})
