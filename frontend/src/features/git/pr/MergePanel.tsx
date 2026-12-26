import { useCallback, useEffect, useId, useMemo, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  CircleHelp,
  ExternalLink,
  GitMerge,
  Loader2,
  RefreshCw,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { ApiError, apiErrorMessage } from '../../../lib/api'
import { Button } from '../../../shared/ui/Button'
import { CalmError } from '../../../shared/ui/CalmError'
import { Card } from '../../../shared/ui/Card'
import { useModalFocus } from '../../../shared/ui/useModalFocus'
import {
  getMergeStatus,
  mergePullRequest,
  type MergeMethod,
  type MergeRequirementState,
  type MergeStatusResponse,
} from './prApi'

const METHOD_LABELS: Record<MergeMethod, string> = {
  merge: 'Merge commit',
  squash: 'Squash and merge',
  rebase: 'Rebase and merge',
}

function requirementMeta(state: MergeRequirementState): { label: string; icon: LucideIcon; iconClass: string } {
  switch (state) {
    case 'met':
      return { label: 'Met', icon: CheckCircle2, iconClass: 'text-success' }
    case 'unmet':
      return { label: 'Blocked', icon: XCircle, iconClass: 'text-danger' }
    case 'warning':
      return { label: 'Warning', icon: AlertTriangle, iconClass: 'text-warning' }
    default:
      return { label: 'Unknown', icon: CircleHelp, iconClass: 'text-muted-foreground' }
  }
}

function isSafeHttpsUrl(raw: string | null): raw is string {
  if (!raw) {
    return false
  }

  try {
    return new URL(raw).protocol === 'https:'
  } catch {
    return false
  }
}

export interface MergePanelProps {
  ticketId: string
  checkoutId: string
  onMerged?: () => void
  className?: string
}

export function MergePanel({ ticketId, checkoutId, onMerged, className }: MergePanelProps) {
  const [status, setStatus] = useState<MergeStatusResponse | null>(null)
  const [resolvedKey, setResolvedKey] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [selectedMethod, setSelectedMethod] = useState<MergeMethod | null>(null)
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [merging, setMerging] = useState(false)
  const [merged, setMerged] = useState(false)

  const key = `${ticketId}:${checkoutId}`

  // `notice` stays visible: it says why the merge was refused.
  const reload = useCallback(async (notice: string | null = null) => {
    try {
      const data = await getMergeStatus(ticketId, checkoutId)
      setStatus(data)
      setError(notice)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load merge status.'))
    } finally {
      setResolvedKey(key)
    }
  }, [checkoutId, key, ticketId])

  useEffect(() => {
    const controller = new AbortController()

    void getMergeStatus(ticketId, checkoutId, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) {
          setStatus(data)
          setError(null)
          setResolvedKey(key)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load merge status.'))
          setResolvedKey(key)
        }
      })

    return () => controller.abort()
  }, [checkoutId, key, ticketId])

  const activeMethod: MergeMethod | null = useMemo(() => {
    if (!status || status.methods.length === 0) {
      return null
    }

    if (selectedMethod && status.methods.includes(selectedMethod)) {
      return selectedMethod
    }

    return status.methods[0] ?? null
  }, [selectedMethod, status])

  const blockingCount = status?.requirements.filter((req) => req.state === 'unmet' || req.state === 'unknown').length ?? 0

  const handleMerge = async () => {
    if (!status || !activeMethod || !status.canMerge) {
      return
    }

    setMerging(true)
    setError(null)

    try {
      await mergePullRequest(ticketId, checkoutId, {
        method: activeMethod,
        expectedHead: status.head,
      })
      setConfirmOpen(false)
      setMerged(true)
      onMerged?.()
    } catch (err: unknown) {
      setConfirmOpen(false)

      if (err instanceof ApiError && err.status === 409) {
        const message =
          err.code === 'head_moved'
            ? 'The pull request branch moved to a new commit. Review the refreshed status before merging.'
            : err.code === 'requirements'
              ? 'Merge requirements changed. Review the refreshed status before merging.'
              : err.message
        await reload(message)
      } else {
        setError(apiErrorMessage(err, 'Could not merge pull request.'))
      }
    } finally {
      setMerging(false)
    }
  }

  const loading = resolvedKey !== key
  const safeUrl = isSafeHttpsUrl(status?.url ?? null) ? status!.url : null
  const canSubmit = Boolean(status?.canMerge && activeMethod && !merging && !merged)

  return (
    <Card as="section" aria-label="Merge pull request" className={`flex flex-col gap-3 ${className ?? ''}`}>
      <header className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="flex items-center gap-2 text-ui font-semibold text-foreground">
          <GitMerge aria-hidden="true" className="size-4 text-primary" />
          <span>Merge status</span>
        </h3>
        <div className="flex items-center gap-1.5">
          <Button variant="ghost" aria-label="Refresh merge status" onClick={() => void reload()} className="h-7 px-2 text-meta">
            <RefreshCw aria-hidden="true" className="size-3.5" />
            <span>Refresh</span>
          </Button>
          {safeUrl && (
            <a
              href={safeUrl}
              target="_blank"
              rel="noreferrer noopener"
              className="inline-flex items-center gap-1 text-meta text-link hover:underline"
            >
              <span>Open</span>
              <ExternalLink aria-hidden="true" className="size-3" />
            </a>
          )}
        </div>
      </header>

      {merged && (
        <p role="status" className="flex items-center gap-1.5 rounded-card border border-success/35 bg-tint-green px-3 py-2 text-ui text-foreground">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
          <span>Pull request merged.</span>
        </p>
      )}

      {error && <CalmError message={error} />}

      {loading ? (
        <div role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Checking merge requirements…</span>
        </div>
      ) : !status ? (
        <p className="text-ui text-muted-foreground">Merge status is unavailable.</p>
      ) : (
        <>
          <ul aria-label="Merge requirements" className="flex flex-col gap-1.5">
            {status.requirements.map((req) => {
              const meta = requirementMeta(req.state)
              const Icon = meta.icon
              return (
                <li key={req.key} className="flex items-start gap-2 rounded-control border border-border bg-surface px-3 py-2 text-ui">
                  <Icon aria-hidden="true" className={`mt-0.5 size-4 shrink-0 ${meta.iconClass}`} />
                  <div className="min-w-0 flex-1">
                    <span className="sr-only">{meta.label}: </span>
                    <span className="text-foreground">{req.text}</span>
                  </div>
                  <span className="shrink-0 text-meta text-muted-foreground">{meta.label}</span>
                </li>
              )
            })}
          </ul>

          {status.methods.length > 0 && !merged && (
            <fieldset className="flex flex-col gap-1.5">
              <legend className="text-meta font-semibold text-muted-foreground">Merge method</legend>
              <div className="flex flex-wrap gap-2">
                {status.methods.map((method) => {
                  const selected = activeMethod === method
                  return (
                    <label
                      key={method}
                      className={`inline-flex cursor-pointer items-center gap-1.5 rounded-control border px-2.5 py-1.5 text-meta ${
                        selected ? 'border-primary bg-muted font-medium text-foreground' : 'border-border bg-card text-muted-foreground hover:text-foreground'
                      }`}
                    >
                      <input
                        type="radio"
                        name={`merge-method-${ticketId}`}
                        value={method}
                        checked={selected}
                        onChange={() => setSelectedMethod(method)}
                      />
                      <span>{METHOD_LABELS[method]}</span>
                    </label>
                  )
                })}
              </div>
            </fieldset>
          )}

          {!merged && (
            <div className="flex flex-col gap-2 pt-1">
              <div className="flex flex-wrap items-center gap-2">
                <Button
                  variant="primary"
                  disabled={!canSubmit}
                  onClick={() => setConfirmOpen(true)}
                >
                  <GitMerge aria-hidden="true" className="size-4" />
                  <span>{activeMethod ? METHOD_LABELS[activeMethod] : 'Merge pull request'}</span>
                </Button>
                <span className="font-mono text-code text-muted-foreground">
                  {status.head.slice(0, 7)}
                </span>
              </div>

              {!status.canMerge && (
                <p className="text-meta text-muted-foreground">
                  {blockingCount > 0 ? `Cannot merge yet: ${blockingCount} open ${blockingCount === 1 ? 'requirement' : 'requirements'}.` : 'Cannot merge here. Open the pull request on the web.'}
                </p>
              )}
            </div>
          )}

          {confirmOpen && activeMethod && (
            <MergeConfirmDialog
              method={activeMethod}
              headSha={status.head}
              busy={merging}
              onConfirm={() => void handleMerge()}
              onClose={() => setConfirmOpen(false)}
            />
          )}
        </>
      )}
    </Card>
  )
}

function MergeConfirmDialog({
  method,
  headSha,
  busy,
  onConfirm,
  onClose,
}: {
  method: MergeMethod
  headSha: string
  busy: boolean
  onConfirm: () => void
  onClose: () => void
}) {
  const id = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({
    open: true,
    busy,
    onCancel: onClose,
  })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <h2 id={`${id}-title`} className="flex items-center gap-2 text-title font-medium text-foreground">
          <GitMerge aria-hidden="true" className="size-5 text-primary" />
          <span>Confirm merge</span>
        </h2>
        <p className="text-ui text-muted-foreground">
          Merge using <strong className="font-semibold text-foreground">{METHOD_LABELS[method]}</strong> at commit{' '}
          <code className="font-mono text-code text-foreground">{headSha.slice(0, 7)}</code> ({headSha})?
        </p>
        <div className="flex justify-end gap-2">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            {busy ? 'Merging…' : 'Confirm merge'}
          </Button>
        </div>
      </section>
    </div>
  )
}
