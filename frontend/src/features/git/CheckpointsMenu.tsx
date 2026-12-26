import { useCallback, useEffect, useId, useRef, useState } from 'react'
import {
  Bookmark,
  CheckCircle2,
  ChevronDown,
  FileDiff,
  History,
  Loader2,
  PauseCircle,
  Plus,
  RotateCcw,
  type LucideIcon,
} from 'lucide-react'
import { api, apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import type { WorkspaceChangesDto } from './gitApi'

export type CheckpointReason = 'turn' | 'takeover' | 'restore' | 'manual'

export interface CheckpointEntry {
  id: string
  createdAt: number
  reason: CheckpointReason
  label: string
  files: number
  additions: number
  deletions: number
}

const checkpointsBase = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/checkpoints`

export const listCheckpoints = (ticketId: string, signal?: AbortSignal) =>
  api<{ checkpoints: CheckpointEntry[] }>(checkpointsBase(ticketId), { signal })

export const createCheckpoint = (ticketId: string, label?: string) =>
  api<CheckpointEntry>(checkpointsBase(ticketId), { method: 'POST', body: label ? { label } : {} })

export const getCheckpointChanges = (ticketId: string, id: string, signal?: AbortSignal) =>
  api<WorkspaceChangesDto>(`${checkpointsBase(ticketId)}/${encodeURIComponent(id)}/changes`, { signal })

export const restoreCheckpoint = (ticketId: string, id: string) =>
  api<{ savedAs: string }>(`${checkpointsBase(ticketId)}/${encodeURIComponent(id)}/restore`, { method: 'POST', body: {} })

function reasonMeta(reason: CheckpointReason): { label: string; icon: LucideIcon; tone: ChipTone } {
  switch (reason) {
    case 'takeover':
      return { label: 'Takeover', icon: PauseCircle, tone: 'warning' }
    case 'restore':
      return { label: 'Restore', icon: RotateCcw, tone: 'running' }
    case 'manual':
      return { label: 'Manual', icon: Bookmark, tone: 'primary' }
    default:
      return { label: 'Turn', icon: History, tone: 'neutral' }
  }
}

export interface CheckpointsMenuProps {
  ticketId: string
  onViewChanges?: (checkpointId: string, changes: WorkspaceChangesDto) => void
  onRestored?: (savedAs: string) => void
  className?: string
}

export function CheckpointsMenu({
  ticketId,
  onViewChanges,
  onRestored,
  className,
}: CheckpointsMenuProps) {
  const [open, setOpen] = useState(false)
  const [checkpoints, setCheckpoints] = useState<CheckpointEntry[]>([])
  const [loaded, setLoaded] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)
  const panelRef = useRef<HTMLElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const [restoreTarget, setRestoreTarget] = useState<CheckpointEntry | null>(null)

  const reload = useCallback(async () => {
    try {
      const data = await listCheckpoints(ticketId)
      setCheckpoints(data.checkpoints)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load checkpoints.'))
    } finally {
      setLoaded(true)
    }
  }, [ticketId])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const controller = new AbortController()

    void listCheckpoints(ticketId, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) {
          setCheckpoints(data.checkpoints)
          setError(null)
          setLoaded(true)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load checkpoints.'))
          setLoaded(true)
        }
      })

    return () => controller.abort()
  }, [open, ticketId])

  useEffect(() => {
    if (!open || restoreTarget) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      const target = event.target as Node

      if (!panelRef.current?.contains(target) && !triggerRef.current?.contains(target)) {
        setOpen(false)
      }
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    window.addEventListener('keydown', onKeyDown, true)
    return () => {
      window.removeEventListener('mousedown', onMouseDown)
      window.removeEventListener('keydown', onKeyDown, true)
    }
  }, [open, restoreTarget])

  const handleCreate = async () => {
    setBusy(true)
    setError(null)
    setStatusMessage(null)

    try {
      await createCheckpoint(ticketId)
      setStatusMessage('Checkpoint saved.')
      await reload()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not save checkpoint.'))
    } finally {
      setBusy(false)
    }
  }

  const handleViewChanges = async (checkpoint: CheckpointEntry) => {
    setBusy(true)
    setError(null)

    try {
      const changes = await getCheckpointChanges(ticketId, checkpoint.id)
      onViewChanges?.(checkpoint.id, changes)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load checkpoint changes.'))
    } finally {
      setBusy(false)
    }
  }

  const handleRestore = async () => {
    if (!restoreTarget) {
      return
    }

    setBusy(true)
    setError(null)
    setStatusMessage(null)

    try {
      const res = await restoreCheckpoint(ticketId, restoreTarget.id)
      setRestoreTarget(null)
      setStatusMessage(`Restored checkpoint. Previous state saved as ${res.savedAs}.`)
      onRestored?.(res.savedAs)
      await reload()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not restore checkpoint.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className={`inline-flex ${className ?? ''}`}>
      <Button
        ref={triggerRef}
        variant="secondary"
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={() => setOpen((prev) => !prev)}
        className="h-8 px-2.5 text-meta"
      >
        <History aria-hidden="true" className="size-3.5" />
        <span>Checkpoints</span>
        <ChevronDown aria-hidden="true" className="size-3.5" />
      </Button>

      {open && (
        // As wide as the row it is in, so it also fits the narrowest sidebar.
        <section
          ref={panelRef}
          role="dialog"
          aria-label="Checkpoints"
          className="absolute inset-x-3 bottom-full z-30 mb-1 flex flex-col gap-2 rounded-card border border-border bg-card p-3 shadow-card-drag"
        >
          <header className="flex items-center justify-between gap-2">
            <h3 className="text-ui font-semibold text-foreground">Checkpoints</h3>
            <Button
              variant="secondary"
              disabled={busy}
              onClick={() => void handleCreate()}
              className="h-7 px-2 text-meta"
            >
              <Plus aria-hidden="true" className="size-3.5" />
              <span>Save</span>
            </Button>
          </header>

          {statusMessage && (
            <p role="status" className="flex items-start gap-1.5 text-meta text-success">
              <CheckCircle2 aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span>{statusMessage}</span>
            </p>
          )}

          {error && <CalmError message={error} />}

          {!loaded ? (
            <div role="status" className="flex items-center gap-2 py-3 text-meta text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              <span>Loading checkpoints…</span>
            </div>
          ) : checkpoints.length === 0 && !error ? (
            <p className="py-3 text-center text-meta text-muted-foreground">No checkpoints yet.</p>
          ) : (
            <ul className="flex max-h-72 flex-col gap-2 overflow-y-auto">
              {checkpoints.map((cp) => {
                const meta = reasonMeta(cp.reason)
                return (
                  <li key={cp.id} className="flex flex-col gap-1.5 rounded-control border border-border bg-surface p-2.5 text-meta">
                    <div className="flex items-center justify-between gap-2">
                      <Chip tone={meta.tone} icon={meta.icon}>
                        {meta.label}
                      </Chip>
                      <span className="font-mono text-code tabular-nums">
                        <span className="text-success">+{cp.additions}</span>{' '}
                        <span className="text-danger">-{cp.deletions}</span>
                      </span>
                    </div>
                    <p className="font-medium text-foreground">{cp.label}</p>
                    <div className="flex items-center justify-between gap-2 text-muted-foreground">
                      <span>
                        {new Date(cp.createdAt).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })} · {cp.files}{' '}
                        {cp.files === 1 ? 'file' : 'files'}
                      </span>
                      <div className="flex items-center gap-1">
                        {onViewChanges && (
                          <button
                            type="button"
                            disabled={busy}
                            onClick={() => void handleViewChanges(cp)}
                            className="inline-flex cursor-pointer items-center gap-1 rounded-control px-1.5 py-0.5 text-meta text-foreground hover:bg-muted"
                          >
                            <FileDiff aria-hidden="true" className="size-3.5" />
                            <span>Changes</span>
                          </button>
                        )}
                        <button
                          type="button"
                          disabled={busy}
                          onClick={() => setRestoreTarget(cp)}
                          className="inline-flex cursor-pointer items-center gap-1 rounded-control px-1.5 py-0.5 text-meta text-link hover:bg-muted"
                        >
                          <RotateCcw aria-hidden="true" className="size-3.5" />
                          <span>Restore</span>
                        </button>
                      </div>
                    </div>
                  </li>
                )
              })}
            </ul>
          )}
        </section>
      )}

      {restoreTarget && (
        <RestoreCheckpointDialog
          checkpoint={restoreTarget}
          busy={busy}
          onConfirm={() => void handleRestore()}
          onClose={() => setRestoreTarget(null)}
        />
      )}
    </div>
  )
}

function RestoreCheckpointDialog({
  checkpoint,
  busy,
  onConfirm,
  onClose,
}: {
  checkpoint: CheckpointEntry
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
          <RotateCcw aria-hidden="true" className="size-5 text-primary" />
          <span>Restore checkpoint?</span>
        </h2>
        <p className="text-ui text-muted-foreground">
          Restore <strong className="font-semibold text-foreground">{checkpoint.label}</strong>? Your current workspace state will be saved as a new checkpoint first.
        </p>
        <div className="flex justify-end gap-2">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            {busy ? 'Restoring…' : 'Restore'}
          </Button>
        </div>
      </section>
    </div>
  )
}
