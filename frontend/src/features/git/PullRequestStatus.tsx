import { CircleHelp, GitPullRequest, RefreshCw } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { getPullRequest, refreshPullRequest, type PullRequestSnapshot as Snapshot } from './checkoutApi'
import { isSafeHttpsUrl } from './PullRequestChecks'

interface Props {
  project: string
  ticket: string
  branch: string
  checkout: string
  onOpenPullRequest?: (create?: boolean) => void
}

export function PullRequestStatus({ project, ticket, branch, checkout, onOpenPullRequest }: Props) {
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const sequence = useRef(0)

  const load = useCallback(
    (signal?: AbortSignal) => {
      const request = ++sequence.current
      return getPullRequest(ticket, branch, signal)
        .then((data) => {
          if (!signal?.aborted && request === sequence.current) {
            setSnapshot(data.snapshot ?? null)
            setError('')
          }
        })
        .catch((e: unknown) => {
          if (!signal?.aborted && request === sequence.current) {
            setError(apiErrorMessage(e, 'Could not load pull request.'))
          }
        })
    },
    [ticket, branch],
  )

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  useRealtimeEvents(
    useRealtime(),
    ['PullRequestChanged'],
    project,
    useCallback(
      (events) => {
        if (!events || events.some((e) => e.ticketId === ticket)) {
          void load()
        }
      },
      [load, ticket],
    ),
  )

  async function refresh(createDraft: boolean) {
    setBusy(true)
    setError('')
    const request = ++sequence.current
    try {
      const data = await refreshPullRequest(ticket, checkout, createDraft)
      if (request === sequence.current) {
        setSnapshot(data.snapshot)
      }
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not refresh pull request.'))
    } finally {
      setBusy(false)
    }
  }

  const isGitLab = snapshot?.provider === 'gitlab'
  const prefix = isGitLab ? 'MR !' : 'PR #'
  const safeUrl = isSafeHttpsUrl(snapshot?.url, snapshot?.host) ? snapshot.url : null

  return (
    <section aria-label={isGitLab ? 'GitLab merge request' : 'GitHub pull request'} className="flex flex-col gap-1 text-meta">
      <div className="flex flex-wrap items-center gap-2">
        <GitPullRequest aria-hidden="true" className="size-3.5 shrink-0" />
        {snapshot?.number &&
          (onOpenPullRequest ? (
            <button
              type="button"
              onClick={() => onOpenPullRequest(false)}
              className="cursor-pointer font-medium text-link underline underline-offset-2"
            >
              {prefix}
              {snapshot.number} · {snapshot.state}
            </button>
          ) : safeUrl ? (
            <a className="text-link underline" href={safeUrl} target="_blank" rel="noreferrer noopener">
              {prefix}
              {snapshot.number} · {snapshot.state}
            </a>
          ) : (
            <span>
              {prefix}
              {snapshot.number} · {snapshot.state}
            </span>
          ))}
        {snapshot?.review && <span>{snapshot.review}</span>}
        {snapshot?.number && <span title={snapshot.head ?? undefined}>Checks · {snapshot.checks}</span>}
        <button
          type="button"
          disabled={busy}
          onClick={() => void refresh(false)}
          className="inline-flex cursor-pointer items-center gap-1 underline"
        >
          <RefreshCw aria-hidden="true" className="size-3" />
          {snapshot ? 'Refresh PR' : 'Find pull request'}
        </button>
        {onOpenPullRequest ? (
          (!snapshot || !snapshot.number) && (
            <button
              type="button"
              disabled={busy}
              onClick={() => onOpenPullRequest(true)}
              className="cursor-pointer text-link underline underline-offset-2"
            >
              {isGitLab ? 'Create merge request' : 'Create pull request'}
            </button>
          )
        ) : (
          snapshot &&
          !snapshot.number &&
          !snapshot.error && (
            <button
              type="button"
              disabled={busy}
              onClick={() => void refresh(true)}
              className="cursor-pointer underline"
            >
              Create draft PR
            </button>
          )
        )}
      </div>
      {snapshot?.failed?.map((check, i) => {
        const logUrl = isSafeHttpsUrl(check.url, snapshot.host) ? check.url : null
        return (
          <p key={i}>
            {logUrl ? (
              <a className="text-link underline" href={logUrl} target="_blank" rel="noreferrer noopener">
                {check.name} logs
              </a>
            ) : (
              check.name
            )}
          </p>
        )
      })}
      {(error || snapshot?.error) && (
        <p role="status" className="flex items-center gap-1">
          <CircleHelp aria-hidden="true" className="size-3.5 shrink-0" />
          {error || snapshot?.error}
        </p>
      )}
    </section>
  )
}
