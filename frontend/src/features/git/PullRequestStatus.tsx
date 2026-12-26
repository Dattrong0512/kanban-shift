import { CircleHelp, GitPullRequest, RefreshCw } from 'lucide-react'
import type { PullRequestState } from './usePullRequest'

/** One line about the pull request of the branch. Everything else is in its own tab. */
export function PullRequestStatus({ pullRequest, onOpen }: { pullRequest: PullRequestState; onOpen: (create: boolean) => void }) {
  const { snapshot, busy, error, refresh } = pullRequest
  const isGitLab = snapshot?.provider === 'gitlab'
  const problem = error || snapshot?.error

  return (
    <section aria-label={isGitLab ? 'GitLab merge request' : 'GitHub pull request'} className="flex flex-col gap-1 text-meta">
      <div className="flex flex-wrap items-center gap-2">
        <GitPullRequest aria-hidden="true" className="size-3.5 shrink-0" />
        <button type="button" onClick={() => onOpen(!snapshot?.number)} className="cursor-pointer font-medium text-link underline underline-offset-2">
          {snapshot?.number ? `${isGitLab ? 'MR !' : 'PR #'}${snapshot.number} · ${snapshot.state}` : isGitLab ? 'Create merge request' : 'Create pull request'}
        </button>
        {snapshot?.review && <span>{snapshot.review}</span>}
        {snapshot?.number && <span title={snapshot.head ?? undefined}>Checks · {snapshot.checks}</span>}
        <button type="button" disabled={busy} onClick={() => void refresh()} className="inline-flex cursor-pointer items-center gap-1 underline">
          <RefreshCw aria-hidden="true" className={`size-3 ${busy ? 'animate-spin motion-reduce:animate-none' : ''}`} />
          {snapshot ? 'Refresh PR' : 'Find pull request'}
        </button>
      </div>
      {problem && (
        <p role="status" className="flex items-center gap-1">
          <CircleHelp aria-hidden="true" className="size-3.5 shrink-0" />
          {problem}
        </p>
      )}
    </section>
  )
}
