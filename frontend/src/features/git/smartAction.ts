export interface SmartActionInput {
  conflicts: number
  changes: number
  merging: boolean
  branch: string | null
  isBase: boolean
  upstream: { name: string; gone: boolean } | null
  /** A remote branch with the name of this one. */
  remoteBranch: string | null
  hasRemote: boolean
  upstreamAhead: number
  upstreamBehind: number
  baseBehind: number
  baseAhead: number
  baseName: string | null
  pullRequest: {
    number: number
    state: string
  } | null
  provider: 'github' | 'gitlab' | null
  busy: string | null
}

export interface SmartAction {
  kind:
    | 'resolveConflicts'
    | 'continueMerge'
    | 'commit'
    | 'publish'
    | 'track'
    | 'sync'
    | 'push'
    | 'pull'
    | 'updateFromBase'
    | 'createPullRequest'
    | 'viewPullRequest'
    | 'none'
  label: string
  detail: string | null
  disabledReason: string | null
}

function countLabel(count: number, noun: string): string {
  return `${count} ${noun}${count === 1 ? '' : 's'}`
}

export function nextGitAction(input: SmartActionInput): SmartAction {
  const action = (
    kind: SmartAction['kind'],
    label: string,
    detail: string | null = null,
    disabledReason: string | null = null,
  ): SmartAction => ({
    kind,
    label,
    detail,
    disabledReason: input.busy ?? disabledReason,
  })

  if (input.branch === null) {
    return {
      kind: 'none',
      label: 'Up to date',
      detail: null,
      disabledReason: 'Check out a branch first.',
    }
  }

  if (input.conflicts > 0) {
    return action('resolveConflicts', `Resolve ${countLabel(input.conflicts, 'conflict')}`)
  }

  if (input.merging) {
    return action('continueMerge', 'Continue merge')
  }

  if (input.changes > 0) {
    return action('commit', `Commit ${countLabel(input.changes, 'file')}`)
  }

  if (input.upstream === null || input.upstream.gone) {
    const disabledReason = input.hasRemote ? null : 'Add a remote first.'

    if (input.upstream === null && input.remoteBranch) {
      return action('track', `Track ${input.remoteBranch}`, null, disabledReason)
    }

    return action('publish', 'Publish branch', null, disabledReason)
  }

  if (input.upstreamAhead > 0 && input.upstreamBehind > 0) {
    return action(
      'sync',
      `Sync ↓${input.upstreamBehind} ↑${input.upstreamAhead}`,
      `Pull from and push to this branch's upstream (${input.upstream.name}).`,
    )
  }

  if (input.upstreamBehind > 0) {
    return action('pull', `Pull ${countLabel(input.upstreamBehind, 'commit')}`)
  }

  if (input.upstreamAhead > 0) {
    return action('push', `Push ${countLabel(input.upstreamAhead, 'commit')}`)
  }

  if (input.baseBehind > 0) {
    return action(
      'updateFromBase',
      `Update from ${input.baseName ?? 'base branch'} (${input.baseBehind} new)`,
      'Merge the base branch into this branch locally without pushing.',
    )
  }

  const requestName = input.provider === 'gitlab' ? 'merge request' : 'pull request'
  const request = input.pullRequest
  const hasOpenRequest = request !== null && !['merged', 'closed'].includes(request.state.toLowerCase())

  if (input.baseAhead > 0 && !input.isBase && input.provider !== null && !hasOpenRequest) {
    return action('createPullRequest', `Create ${requestName}`)
  }

  if (request !== null) {
    return action('viewPullRequest', `View ${requestName} #${request.number}`)
  }

  return action('none', 'Up to date')
}
