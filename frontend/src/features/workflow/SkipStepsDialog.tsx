import { AlertTriangle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { columnLabel, notVerified, type Column } from './workflowApi'

interface Props {
  ticketKey: string
  target: Column
  skipped: Column[]
  busy?: boolean
  onCancel: () => void
  onConfirm: () => void
}

/** D26: moving a ticket past steps that did not pass is the user's choice, and it is confirmed once. */
export function SkipStepsDialog({ ticketKey, target, skipped, busy = false, onCancel, onConfirm }: Props) {
  const { dialogRef, initialFocusRef: cancelRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, busy, onCancel })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="skip-steps-title"
        aria-describedby="skip-steps-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex min-w-0 flex-col gap-1">
            <h2 id="skip-steps-title" className="font-serif text-title font-medium leading-snug text-foreground">
              Move {ticketKey} to {columnLabel(target)}?
            </h2>
            <div id="skip-steps-body" className="flex flex-col gap-2 text-ui leading-relaxed text-muted-foreground">
              <p>
                This skips <span className="font-medium text-foreground">{skipped.map(columnLabel).join(', ')}</span>. A running step stops.
              </p>
              {notVerified(skipped) && <p>The ticket is shown as “Not verified” when it is done.</p>}
            </div>
          </div>
        </div>
        <div className="flex justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            Skip and move
          </Button>
        </div>
      </section>
    </div>
  )
}
