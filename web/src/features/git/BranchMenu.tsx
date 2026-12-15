import { useEffect, useRef, useState } from 'react'
import { ArrowDown, ArrowUp, ChevronDown, CircleDot, Cloud, GitBranch, Loader2, RefreshCw, XCircle } from 'lucide-react'
import { ApiError } from '../../lib/api'
import { gitBranches, gitFetch, gitSwitch, type BranchList } from '../../lib/git'
import type { GitStatusState } from './useGitStatus'

interface Props {
  projectId: string
  git: GitStatusState
}

function ago(ms: number | null): string {
  if (!ms) {
    return 'never'
  }

  const minutes = Math.round((Date.now() - ms) / 60000)

  if (minutes < 1) {
    return 'just now'
  }

  if (minutes < 60) {
    return `${minutes} min ago`
  }

  return `${Math.round(minutes / 60)} h ago`
}

/** Top-bar branch selector (plan §13): ahead/behind, on-demand fetch, switch, check out remote branches. */
export function BranchMenu({ projectId, git }: Props) {
  const { status, setStatus } = git
  const [open, setOpen] = useState(false)
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const root = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    let cancelled = false

    gitBranches(projectId)
      .then((b) => {
        if (!cancelled) {
          setBranches(b)
        }
      })
      .catch((e: unknown) => {
        if (!cancelled) {
          setError(e instanceof ApiError ? e.message : 'Could not list branches.')
        }
      })

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setOpen(false)
      }
    }

    const onClick = (e: MouseEvent) => {
      if (root.current && !root.current.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('keydown', onKey)
    window.addEventListener('mousedown', onClick)

    return () => {
      cancelled = true
      window.removeEventListener('keydown', onKey)
      window.removeEventListener('mousedown', onClick)
    }
  }, [open, projectId, status?.branch])

  const run = async (label: string, action: () => Promise<void>) => {
    setBusy(label)
    setError(null)

    try {
      await action()
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'Git command failed.')
    } finally {
      setBusy(null)
    }
  }

  const refresh = () =>
    run('fetch', async () => {
      setStatus(await gitFetch(projectId))
      setBranches(await gitBranches(projectId))
    })

  const switchTo = (branch: string, fromRemote?: string) =>
    run(branch, async () => {
      setStatus(await gitSwitch(projectId, branch, fromRemote))
      setOpen(false)
    })

  if (!status) {
    return null
  }

  const label = status.detached ? `detached ${status.headSha?.slice(0, 7) ?? ''}` : (status.branch ?? '—')
  const remoteOnly = branches?.remote.filter((r) => !r.hasLocal) ?? []

  return (
    <div ref={root} className="relative">
      <button
        type="button"
        aria-haspopup="true"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
        title="Branches"
        className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 font-mono text-[12px] hover:bg-muted"
      >
        <GitBranch aria-hidden="true" className="size-3.5" />
        <span className="max-w-[200px] truncate">{label}</span>
        {status.hasTrackedChanges && <CircleDot aria-label="uncommitted changes" className="size-3 text-warning" />}
        {status.ahead > 0 && (
          <span className="inline-flex items-center" aria-label={`${status.ahead} to push`}>
            <ArrowUp aria-hidden="true" className="size-3" />
            {status.ahead}
          </span>
        )}
        {status.behind > 0 && (
          <span className="inline-flex items-center" aria-label={`${status.behind} to pull`}>
            <ArrowDown aria-hidden="true" className="size-3" />
            {status.behind}
          </span>
        )}
        {!status.upstream && status.branch && <Cloud aria-label="not published" className="size-3 text-muted-foreground" />}
        <ChevronDown aria-hidden="true" className="size-3 text-muted-foreground" />
      </button>

      {open && (
        <div role="dialog" aria-label="Branches" className="absolute left-0 top-9 z-20 w-[360px] rounded-card border border-border bg-surface p-2 shadow-lg">
          <div className="flex items-center gap-2 px-1 pb-2">
            <span className="text-[12px] text-muted-foreground">
              {status.upstream ? (
                <>
                  Tracking <code className="font-mono">{status.upstream}</code> · fetched {ago(status.lastFetchedAt)}
                </>
              ) : (
                'Not published yet'
              )}
            </span>
            <button
              type="button"
              onClick={() => void refresh()}
              disabled={busy !== null}
              className="ml-auto inline-flex h-7 items-center gap-1 rounded-card border border-border px-2 text-[12px] disabled:opacity-50"
            >
              <RefreshCw aria-hidden="true" className={`size-3.5 ${busy === 'fetch' ? 'animate-spin' : ''}`} />
              Fetch
            </button>
          </div>

          {error && (
            <p role="alert" className="flex items-start gap-1 px-1 pb-2 text-[12px] text-danger">
              <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" /> {error}
            </p>
          )}

          {!branches && (
            <p className="flex items-center gap-2 p-2 text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Loading branches…
            </p>
          )}

          {branches && (
            <div className="max-h-[320px] overflow-y-auto">
              <h3 className="px-1 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Local</h3>
              <ul>
                {branches.local.map((b) => (
                  <li key={b.name}>
                    <button
                      type="button"
                      disabled={b.isCurrent || busy !== null}
                      onClick={() => void switchTo(b.name)}
                      title={b.worktreePath && !b.isCurrent ? `Checked out at ${b.worktreePath}` : b.subject}
                      className="flex w-full items-center gap-2 rounded-card px-1 py-1 text-left hover:bg-muted disabled:cursor-default disabled:hover:bg-transparent"
                    >
                      <GitBranch aria-hidden="true" className={`size-3.5 shrink-0 ${b.isCurrent ? 'text-primary' : 'text-muted-foreground'}`} />
                      <span className={`min-w-0 flex-1 truncate font-mono text-[12px] ${b.isCurrent ? 'font-semibold' : ''}`}>{b.name}</span>
                      {busy === b.name && <Loader2 aria-hidden="true" className="size-3.5 animate-spin" />}
                      {b.upstreamGone && <span className="text-[12px] text-warning">gone</span>}
                      {b.ahead > 0 && <span className="font-mono text-[12px]">↑{b.ahead}</span>}
                      {b.behind > 0 && <span className="font-mono text-[12px]">↓{b.behind}</span>}
                      {b.isCurrent && <span className="text-[12px] text-muted-foreground">current</span>}
                    </button>
                  </li>
                ))}
              </ul>

              {remoteOnly.length > 0 && (
                <>
                  <h3 className="mt-2 px-1 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Remote only</h3>
                  <ul>
                    {remoteOnly.map((r) => (
                      <li key={r.name}>
                        <button
                          type="button"
                          disabled={busy !== null}
                          onClick={() => void switchTo(r.shortName, r.name)}
                          title={`Create local branch ${r.shortName} tracking ${r.name}`}
                          className="flex w-full items-center gap-2 rounded-card px-1 py-1 text-left hover:bg-muted"
                        >
                          <Cloud aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                          <span className="min-w-0 flex-1 truncate font-mono text-[12px]">{r.name}</span>
                          {busy === r.shortName && <Loader2 aria-hidden="true" className="size-3.5 animate-spin" />}
                        </button>
                      </li>
                    ))}
                  </ul>
                </>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  )
}
