import { Trash2 } from 'lucide-react'
import { Button } from '../../shared/ui'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { countOf, formatBytes } from './evidenceApi'

interface Props {
  runs: number
  files: number
  sizeBytes: number
  busy: boolean
  /** Shown first, for example why these files are deleted. */
  reason?: string
  onCancel: () => void
  onConfirm: () => void
}

/** Evidence files do not go to the recycle bin, so every delete is confirmed with the exact count and size. */
export function DeleteEvidenceDialog({ runs, files, sizeBytes, busy, reason, onCancel, onConfirm }: Props) {
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, busy, onCancel })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="delete-evidence-title"
        aria-describedby="delete-evidence-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-2.5">
          <Trash2 aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-danger" />
          <div className="flex flex-col gap-1">
            <h2 id="delete-evidence-title" className="font-serif text-title font-medium leading-snug text-foreground">
              Delete {countOf(files, 'file')} ({formatBytes(sizeBytes)})?
            </h2>
            <div id="delete-evidence-body" className="flex flex-col gap-2 text-ui leading-relaxed text-muted-foreground">
              {reason && <p>{reason}</p>}
              <p>
                This deletes the evidence of {countOf(runs, 'run')} for good. It cannot be undone. Test results and history stay.
              </p>
            </div>
          </div>
        </div>
        <div className="flex justify-end gap-2 pt-1">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            {busy ? 'Deleting…' : 'Delete'}
          </Button>
        </div>
      </section>
    </div>
  )
}
