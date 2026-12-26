import { expect, test } from 'vitest'
import { nextGitAction } from './smartAction'
import type { SmartAction, SmartActionInput } from './smartAction'

const cleanBranch: SmartActionInput = {
  conflicts: 0,
  changes: 0,
  merging: false,
  branch: 'x',
  isBase: false,
  upstream: { name: 'origin/x', gone: false },
  remoteBranchExists: true,
  hasRemote: true,
  upstreamAhead: 0,
  upstreamBehind: 0,
  baseBehind: 0,
  baseAhead: 0,
  baseName: 'main',
  pullRequest: null,
  provider: 'github',
  busy: null,
}

const cases: {
  input: Partial<SmartActionInput>
  kind: SmartAction['kind']
  label: string
}[] = [
  {
    input: { conflicts: 3, merging: true, changes: 5 },
    kind: 'resolveConflicts',
    label: 'Resolve 3 conflicts',
  },
  {
    input: { conflicts: 1 },
    kind: 'resolveConflicts',
    label: 'Resolve 1 conflict',
  },
  {
    input: { merging: true, changes: 5 },
    kind: 'continueMerge',
    label: 'Continue merge',
  },
  {
    input: { changes: 5, upstream: null, remoteBranchExists: false },
    kind: 'commit',
    label: 'Commit 5 files',
  },
  { input: { changes: 1 }, kind: 'commit', label: 'Commit 1 file' },
  {
    input: { upstream: null, remoteBranchExists: false, baseBehind: 4 },
    kind: 'publish',
    label: 'Publish branch',
  },
  {
    input: { upstream: { name: 'origin/old', gone: true }, upstreamAhead: 1 },
    kind: 'publish',
    label: 'Publish branch',
  },
  {
    input: { upstream: null, baseBehind: 4 },
    kind: 'track',
    label: 'Track origin/x',
  },
  {
    input: { upstreamAhead: 1, upstreamBehind: 2, baseBehind: 4, baseAhead: 3 },
    kind: 'sync',
    label: 'Sync ↓2 ↑1',
  },
  {
    input: { upstreamBehind: 2, baseAhead: 3 },
    kind: 'pull',
    label: 'Pull 2 commits',
  },
  { input: { upstreamBehind: 1 }, kind: 'pull', label: 'Pull 1 commit' },
  {
    input: { upstreamAhead: 1, baseBehind: 4 },
    kind: 'push',
    label: 'Push 1 commit',
  },
  { input: { upstreamAhead: 2 }, kind: 'push', label: 'Push 2 commits' },
  {
    input: { baseBehind: 4, baseAhead: 3 },
    kind: 'updateFromBase',
    label: 'Update from main (4 new)',
  },
  {
    input: { baseAhead: 3, pullRequest: { number: 12, state: 'closed' } },
    kind: 'createPullRequest',
    label: 'Create pull request',
  },
  {
    input: { baseAhead: 3, provider: 'gitlab', pullRequest: { number: 12, state: 'merged' } },
    kind: 'createPullRequest',
    label: 'Create merge request',
  },
  {
    input: { baseAhead: 3, pullRequest: { number: 12, state: 'open' } },
    kind: 'viewPullRequest',
    label: 'View pull request #12',
  },
  {
    input: { baseAhead: 3, provider: 'gitlab', pullRequest: { number: 12, state: 'draft' } },
    kind: 'viewPullRequest',
    label: 'View merge request #12',
  },
  {
    input: { pullRequest: { number: 12, state: 'closed' } },
    kind: 'viewPullRequest',
    label: 'View pull request #12',
  },
  { input: { baseAhead: 3, isBase: true }, kind: 'none', label: 'Up to date' },
  { input: { baseAhead: 3, provider: null }, kind: 'none', label: 'Up to date' },
  { input: {}, kind: 'none', label: 'Up to date' },
]

test.each(cases)('chooses $label for $input', ({ input, kind, label }) => {
  expect(nextGitAction({ ...cleanBranch, ...input })).toMatchObject({
    kind,
    label,
    disabledReason: null,
  })
})

test('uses the configured upstream for sync', () => {
  const action = nextGitAction({
    ...cleanBranch,
    upstream: { name: 'fork/x', gone: false },
    upstreamAhead: 1,
    upstreamBehind: 2,
    baseBehind: 4,
  })

  expect(action.detail).toBe("Pull from and push to this branch's upstream (fork/x).")
})

test('describes a base update as a local merge without a push', () => {
  const action = nextGitAction({ ...cleanBranch, baseBehind: 1 })

  expect(action.detail).toBe('Merge the base branch into this branch locally without pushing.')
})

test('disables publishing when no remote is configured', () => {
  expect(nextGitAction({
    ...cleanBranch,
    upstream: null,
    remoteBranchExists: false,
    hasRemote: false,
  })).toMatchObject({
    kind: 'publish',
    disabledReason: 'Add a remote first.',
  })
})

test('disables the selected action while Git is busy', () => {
  expect(nextGitAction({ ...cleanBranch, changes: 1, busy: 'Fetching changes.' })).toEqual({
    kind: 'commit',
    label: 'Commit 1 file',
    detail: null,
    disabledReason: 'Fetching changes.',
  })
})

test('requires a checked-out branch', () => {
  expect(nextGitAction({ ...cleanBranch, branch: null, changes: 1 })).toMatchObject({
    kind: 'none',
    disabledReason: 'Check out a branch first.',
  })
})
