import { useCallback, useEffect, useId, useState } from 'react'
import {
  AlertTriangle,
  ArrowDownToLine,
  CheckCircle2,
  GitBranch,
  GitMerge,
  Loader2,
  RefreshCw,
} from 'lucide-react'
import { api, apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { Chip } from '../../shared/ui/Chip'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import type { ActionState } from '../git/checkoutApi'

export type BringToLocalMode = 'checkout' | 'merge' | 'apply'

export interface BringToLocalState {
  target: {
    path: string
    branch: string | null
    clean: boolean
  }
  ticketBranch: string
  ahead: number
  behind: number
  hasUncommitted: boolean
  token: string
  options: Record<BringToLocalMode, ActionState>
  conflicts: string[]
}

export interface BringToLocalResult {
  path: string
  branch: string
}

const localBase = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/local`

export const getBringToLocal = (ticketId: string, signal?: AbortSignal) =>
  api<BringToLocalState>(localBase(ticketId), { signal })

export const applyBringToLocal = (ticketId: string, mode: BringToLocalMode, token: string) =>
  api<BringToLocalResult>(localBase(ticketId), { method: 'POST', body: { mode, token } })

const MODES: readonly { id: BringToLocalMode; label: string; description: string; icon: typeof GitBranch }[] = [
  {
    id: 'checkout',
    label: 'Checkout branch',
    description: 'Switch your local folder to the ticket branch.',
    icon: GitBranch,
  },
  {
    id: 'merge',
    label: 'Merge into local',
    description: 'Merge committed ticket work into your current local branch.',
    icon: GitMerge,
  },
  {
    id: 'apply',
    label: 'Apply changes',
    description: 'Copy uncommitted edits into your local folder without committing.',
    icon: ArrowDownToLine,
  },
]

export interface BringToLocalDialogProps {
  ticketId: string
  onDone?: (result: BringToLocalResult) => void
  onClose: () => void
}

export function BringToLocalDialog({ ticketId, onDone, onClose }: BringToLocalDialogProps) {
  const id = useId()
  const [state, setState] = useState<BringToLocalState | null>(null)
  const [resolvedTicketId, setResolvedTicketId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [selectedMode, setSelectedMode] = useState<BringToLocalMode | null>(null)
  const [busy, setBusy] = useState(false)
  const [result, setResult] = useState<BringToLocalResult | null>(null)

  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({
    open: true,
    busy,
    onCancel: onClose,
  })

  const reload = useCallback(async () => {
    try {
      const data = await getBringToLocal(ticketId)
      setState(data)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not inspect the local folder.'))
    } finally {
      setResolvedTicketId(ticketId)
    }
  }, [ticketId])

  useEffect(() => {
    const controller = new AbortController()

    void getBringToLocal(ticketId, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) {
          setState(data)
          setError(null)
          setResolvedTicketId(ticketId)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not inspect the local folder.'))
          setResolvedTicketId(ticketId)
        }
      })

    return () => controller.abort()
  }, [ticketId])

  const activeMode: BringToLocalMode | null = (() => {
    if (!state) {
      return null
    }

    if (selectedMode && state.options[selectedMode].enabled) {
      return selectedMode
    }

    return MODES.find((mode) => state.options[mode.id].enabled)?.id ?? null
  })()

  const submit = async () => {
    if (!state || !activeMode || !state.options[activeMode].enabled) {
      return
    }

    setBusy(true)
    setError(null)

    try {
      const next = await applyBringToLocal(ticketId, activeMode, state.token)
      setResult(next)
      onDone?.(next)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not bring changes to local.'))
    } finally {
      setBusy(false)
    }
  }

  const loading = resolvedTicketId !== ticketId

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        className="flex max-h-full w-full max-w-lg flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <header className="flex items-center justify-between gap-2">
          <h2 id={`${id}-title`} className="flex items-center gap-2 text-title font-medium text-foreground">
            <ArrowDownToLine aria-hidden="true" className="size-5 text-primary" />
            <span>Bring to local</span>
          </h2>
          {!result && (
            <Button variant="ghost" aria-label="Refresh local status" onClick={() => void reload()} className="h-7 px-2 text-meta">
              <RefreshCw aria-hidden="true" className="size-3.5" />
              <span>Refresh</span>
            </Button>
          )}
        </header>

        {error && <CalmError message={error} />}

        {result ? (
          <div className="flex flex-col gap-3">
            <p role="status" className="flex items-center gap-2 rounded-card border border-success/35 bg-tint-green px-3 py-2 text-ui text-foreground">
              <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
              <span>
                Updated <code className="font-mono text-code">{result.branch}</code> in{' '}
                <code className="font-mono text-code break-all">{result.path}</code>.
              </span>
            </p>
            <div className="flex justify-end">
              <Button ref={initialFocusRef} variant="primary" onClick={onClose}>
                Done
              </Button>
            </div>
          </div>
        ) : loading ? (
          <div role="status" className="flex items-center gap-2 py-4 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Checking local folder…</span>
          </div>
        ) : !state ? (
          <div className="flex justify-end">
            <Button ref={initialFocusRef} variant="secondary" onClick={onClose}>
              Close
            </Button>
          </div>
        ) : (
          <>
            <div className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3 text-meta">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <span className="font-semibold text-foreground">Local folder</span>
                <Chip tone={state.target.clean ? 'success' : 'warning'} icon={state.target.clean ? CheckCircle2 : AlertTriangle}>
                  {state.target.clean ? 'Clean' : 'Has local edits'}
                </Chip>
              </div>
              <code className="font-mono text-code break-all text-muted-foreground">{state.target.path}</code>
              <div className="flex flex-wrap items-center gap-2 text-muted-foreground">
                <span>
                  Local: <code className="font-mono text-code text-foreground">{state.target.branch ?? 'detached'}</code>
                </span>
                <span>
                  Ticket: <code className="font-mono text-code text-foreground">{state.ticketBranch}</code>
                </span>
                <span className="font-mono text-code">
                  ↑{state.ahead} ↓{state.behind}
                </span>
              </div>
              {state.hasUncommitted && (
                <p className="flex items-center gap-1.5 text-warning">
                  <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>The ticket workspace has uncommitted changes.</span>
                </p>
              )}
            </div>

            {state.conflicts.length > 0 && (
              <div className="rounded-card border border-danger/35 bg-card p-3 text-meta">
                <p className="flex items-center gap-1.5 font-medium text-danger">
                  <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                  <span>Potential conflicts</span>
                </p>
                <ul className="mt-1.5 list-disc pl-5 font-mono text-code text-foreground">
                  {state.conflicts.map((file) => (
                    <li key={file}>{file}</li>
                  ))}
                </ul>
              </div>
            )}

            <fieldset className="flex flex-col gap-2">
              <legend className="text-meta font-semibold text-muted-foreground">Choose how to bring work over</legend>
              {MODES.map((mode) => {
                const option = state.options[mode.id]
                const Icon = mode.icon
                const selected = activeMode === mode.id
                return (
                  <label
                    key={mode.id}
                    className={`flex items-start gap-2.5 rounded-card border p-3 ${
                      !option.enabled
                        ? 'cursor-not-allowed border-border bg-surface opacity-60'
                        : selected
                          ? 'cursor-pointer border-primary bg-muted'
                          : 'cursor-pointer border-border bg-card hover:bg-muted/50'
                    }`}
                  >
                    <input
                      type="radio"
                      name={`local-mode-${ticketId}`}
                      value={mode.id}
                      disabled={!option.enabled}
                      checked={selected}
                      onChange={() => setSelectedMode(mode.id)}
                      className="mt-1"
                    />
                    <div className="flex min-w-0 flex-1 flex-col gap-0.5">
                      <span className="flex items-center gap-1.5 text-ui font-medium text-foreground">
                        <Icon aria-hidden="true" className="size-4 shrink-0 text-primary" />
                        <span>{mode.label}</span>
                      </span>
                      <span className="text-meta text-muted-foreground">{mode.description}</span>
                      {!option.enabled && option.reason && (
                        <span className="text-meta text-warning">{option.reason}</span>
                      )}
                    </div>
                  </label>
                )
              })}
            </fieldset>

            <div className="flex justify-end gap-2 pt-1">
              <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onClose}>
                Cancel
              </Button>
              <Button variant="primary" disabled={busy || !activeMode} onClick={() => void submit()}>
                {busy && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
                <span>{busy ? 'Applying…' : 'Bring to local'}</span>
              </Button>
            </div>
          </>
        )}
      </section>
    </div>
  )
}
