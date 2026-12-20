import { useEffect, useRef } from 'react'
import { AlertTriangle, Loader2, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { ApiError } from '../../lib/api'
import type { StartTerminalRequest } from '../../lib/terminals'

export interface BusyConflict {
  activeTerminalId: string
  request: StartTerminalRequest
}

export function extractConflictTerminalId(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.code !== 'terminal_already_open') {
    return null
  }

  const id = error.data?.activeTerminalId
  return typeof id === 'string' && id.trim().length > 0 ? id.trim() : null
}

export function TerminalConflictDialog({
  conflict,
  busy,
  error,
  onGoToOpen,
  onStopAndResume,
  onCancel,
}: {
  conflict: BusyConflict | null
  busy: boolean
  error: string | null
  onGoToOpen: (terminalId: string) => void
  onStopAndResume: (conflict: BusyConflict) => void
  onCancel: () => void
}) {
  const cancelRef = useRef<HTMLButtonElement>(null)
  const busyRef = useRef(busy)
  const onCancelRef = useRef(onCancel)

  useEffect(() => {
    busyRef.current = busy
    onCancelRef.current = onCancel
  }, [busy, onCancel])

  useEffect(() => {
    if (!conflict) {
      return undefined
    }

    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    cancelRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busyRef.current) {
        e.preventDefault()
        onCancelRef.current()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previous && previous.isConnected) {
        previous.focus()
      }
    }
  }, [conflict])

  if (!conflict) {
    return null
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="sessions-conflict-title"
        aria-describedby="sessions-conflict-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="sessions-conflict-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Another terminal is open
            </h2>
            <p id="sessions-conflict-body" className="text-[13px] leading-relaxed text-muted-foreground">
              This ticket already has a running terminal. Switch to it, or stop it and resume this session.
            </p>
          </div>
        </div>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[12.5px] text-danger">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{error}</span>
          </p>
        )}

        <div className="flex flex-wrap justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="ghost" disabled={busy} onClick={onCancel} className="h-8 px-3 text-[12.5px]">
            Cancel
          </Button>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => onGoToOpen(conflict.activeTerminalId)}
            className="h-8 px-3 text-[12.5px]"
          >
            Go to open terminal
          </Button>
          <Button
            variant="primary"
            disabled={busy}
            onClick={() => onStopAndResume(conflict)}
            className="h-8 px-3 text-[12.5px]"
          >
            {busy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            <span>Stop it and resume this one</span>
          </Button>
        </div>
      </section>
    </div>
  )
}
