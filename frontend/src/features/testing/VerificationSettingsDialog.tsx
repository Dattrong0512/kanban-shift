import { useId } from 'react'
import { X } from 'lucide-react'
import { Button } from '../../shared/ui'
import { FormFeedback } from '../../shared/ui/FormFeedback'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { QaApplicationsCard } from './QaApplicationsCard'

export function VerificationSettingsDialog({
  projectId,
  kind = 'all',
  formalError = null,
  automaticFormal,
  onChangeAutomaticFormal,
  onClose,
}: {
  projectId: string
  kind?: 'all' | 'formal' | 'evidence'
  formalError?: string | null
  automaticFormal: boolean | null
  onChangeAutomaticFormal: (automatic: boolean) => void
  onClose: () => void
}) {
  const titleId = useId()
  const title = { all: 'Verification settings', formal: 'Formal Verification settings', evidence: 'Evidence Verification settings' }[kind]
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, onCancel: onClose })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-scrim p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex max-h-[85vh] w-full max-w-3xl flex-col gap-4 overflow-y-auto rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-center justify-between gap-2">
          <h2 id={titleId} className="text-title font-semibold text-foreground">
            {title}
          </h2>
          <Button ref={initialFocusRef} variant="icon" aria-label="Close settings" onClick={onClose}>
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        {kind !== 'evidence' && automaticFormal !== null && (
          <label className="inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
            <input
              type="checkbox"
              checked={automaticFormal}
              onChange={(e) => onChangeAutomaticFormal(e.target.checked)}
              className="settings-switch"
            />
            Run formal verification with every Testing step of this project
          </label>
        )}

        {kind === 'formal' && automaticFormal === null && !formalError && (
          <p role="status" className="text-ui text-muted-foreground">Loading settings…</p>
        )}
        {kind !== 'evidence' && <FormFeedback error={formalError} />}
        {kind !== 'formal' && <QaApplicationsCard projectId={projectId} />}
      </section>
    </div>
  )
}
