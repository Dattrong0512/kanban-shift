import { useEffect, useRef } from 'react'
import { AlertTriangle } from 'lucide-react'
import { Button } from './Button'

interface Props {
  open: boolean
  projectName?: string | null
  busy?: boolean
  onCancel: () => void
  onConfirm: () => void
}

/**
 * First-time-per-project confirmation before enabling Full access (D15).
 * Explains workspace-scoped autonomy and confirms always-denied Git and credential guardrails stay active.
 */
export function FullAccessConfirmDialog({ open, projectName = null, busy = false, onCancel, onConfirm }: Props) {
  const cancelRef = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    cancelRef.current?.focus()
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) {
        e.preventDefault()
        onCancel()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [open, busy, onCancel])

  if (!open) {
    return null
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="full-access-dialog-title"
        aria-describedby="full-access-dialog-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="full-access-dialog-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Enable Full access{projectName ? ` for ${projectName}` : ' for this project'}?
            </h2>
            <div id="full-access-dialog-body" className="flex flex-col gap-2 text-[13px] leading-relaxed text-muted-foreground">
              <p>
                In Full access, the agent can edit files and run shell commands inside the ticket workspace without prompting for approval on each step.
              </p>
              <p>
                KanbanShift still blocks <span className="font-mono text-[12px] text-foreground">git commit</span>,{' '}
                <span className="font-mono text-[12px] text-foreground">git push</span>,{' '}
                <span className="font-mono text-[12px] text-foreground">git reset --hard</span>, branch changes, credential stores, and writes outside the
                ticket workspace.
              </p>
            </div>
          </div>
        </div>
        <div className="flex justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            Enable Full access
          </Button>
        </div>
      </section>
    </div>
  )
}
