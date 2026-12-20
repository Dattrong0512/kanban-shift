import { useEffect, useRef, useState } from 'react'
import { ArrowDown, ArrowUp, ChevronDown, CircleDot, Cloud, GitBranch, Loader2, RefreshCw, XCircle } from 'lucide-react'
import { InlineCodeText } from '../../components/InlineCodeText'
import { apiErrorMessage } from '../../lib/api'
import { gitBranches, gitFetch, gitSwitch, type BranchList } from '../../lib/git'
import type { GitStatusState } from './useGitStatus'

interface Props {
  projectId: string
  git: GitStatusState
  compact?: boolean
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

/** Branch selector pill with ahead/behind, on-demand fetch, and branch switching (refuses dirty tracked trees). */
export function BranchMenu({ projectId, git, compact = false }: Props) {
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
          setError(apiErrorMessage(e, 'Could not list branches.'))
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
      setError(apiErrorMessage(e, 'Git command failed.'))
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
        title="Switch branch"
        className={`inline-flex cursor-pointer items-center gap-1.5 rounded-full border border-input bg-card font-mono text-[12.5px] text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted ${
          compact ? 'h-8 max-w-[200px] px-2.5' : 'h-9 px-3.5'
        }`}
      >
        <GitBranch aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        <span className={compact ? 'min-w-0 truncate' : 'max-w-[180px] truncate'}>{label}</span>
        {status.hasTrackedChanges && <CircleDot aria-label="uncommitted changes" className="size-3 shrink-0 text-warning" />}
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
        {!status.upstream && status.branch && <Cloud aria-label="not published" className="size-3 shrink-0 text-muted-foreground" />}
        <ChevronDown aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Branches"
          className="absolute left-0 top-11 z-20 w-[360px] rounded-card border border-border bg-surface p-3 shadow-card-drag"
        >
          <div className="flex items-center gap-2 pb-2">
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
              className="ml-auto inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-full border border-border bg-card px-3 text-[12px] font-medium text-foreground transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
            >
              <RefreshCw aria-hidden="true" className={`size-3.5 ${busy === 'fetch' ? 'animate-spin motion-reduce:animate-none' : ''}`} />
              Fetch
            </button>
          </div>

          {status.hasTrackedChanges && !error && (
            <p className="flex items-start gap-1.5 pb-2 text-[12px] text-warning">
              <CircleDot aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span>Tracked files have uncommitted changes. Commit or discard them before switching branches.</span>
            </p>
          )}

          {error && (
            <p role="alert" className="flex items-start gap-1.5 pb-2 text-[12px] text-danger">
              <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span>
                <InlineCodeText text={error} />
              </span>
            </p>
          )}

          {!branches && (
            <p className="flex items-center gap-2 p-2 text-[13px] text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              <span>Loading branches…</span>
            </p>
          )}

          {branches && (
            <div className="max-h-[320px] overflow-y-auto">
              <h3 className="px-1.5 py-1 text-[13px] font-semibold text-muted-foreground">Local</h3>
              <ul>
                {branches.local.map((b) => (
                  <li key={b.name}>
                    <button
                      type="button"
                      disabled={b.isCurrent || busy !== null}
                      onClick={() => void switchTo(b.name)}
                      title={b.worktreePath && !b.isCurrent ? `Checked out at ${b.worktreePath}` : b.subject}
                      className="flex w-full cursor-pointer items-center gap-2 rounded-input px-2 py-1.5 text-left transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-default disabled:hover:bg-transparent"
                    >
                      <GitBranch aria-hidden="true" className={`size-3.5 shrink-0 ${b.isCurrent ? 'text-primary' : 'text-muted-foreground'}`} />
                      <span className={`min-w-0 flex-1 truncate font-mono text-[12.5px] ${b.isCurrent ? 'font-semibold text-foreground' : 'text-foreground'}`}>
                        {b.name}
                      </span>
                      {busy === b.name && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
                      {b.upstreamGone && <span className="text-[12px] text-warning">gone</span>}
                      {b.ahead > 0 && <span className="font-mono text-[12px] text-muted-foreground">↑{b.ahead}</span>}
                      {b.behind > 0 && <span className="font-mono text-[12px] text-muted-foreground">↓{b.behind}</span>}
                      {b.isCurrent && <span className="text-[12px] text-muted-foreground">current</span>}
                    </button>
                  </li>
                ))}
              </ul>

              {remoteOnly.length > 0 && (
                <>
                  <h3 className="mt-2 px-1.5 py-1 text-[13px] font-semibold text-muted-foreground">Remote only</h3>
                  <ul>
                    {remoteOnly.map((r) => (
                      <li key={r.name}>
                        <button
                          type="button"
                          disabled={busy !== null}
                          onClick={() => void switchTo(r.shortName, r.name)}
                          title={`Create local branch ${r.shortName} tracking ${r.name}`}
                          className="flex w-full cursor-pointer items-center gap-2 rounded-input px-2 py-1.5 text-left transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                        >
                          <Cloud aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                          <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground">{r.name}</span>
                          {busy === r.shortName && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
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
