import { useId, useState } from 'react'
import { Globe, X } from 'lucide-react'
import { Button } from '../../shared/ui'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { QaApplicationForm } from './QaApplicationForm'

const DISMISS_PREFIX = 'kanbanshift.evidenceSetup.dismissed.'
const SKIP_PREFIX = 'kanbanshift.evidenceSetup.skipped.'
const skippedProjects = new Set<string>()

export function isEvidenceSetupDismissed(projectId: string): boolean {
  try {
    return localStorage.getItem(`${DISMISS_PREFIX}${projectId}`) === '1'
  } catch {
    return false
  }
}

export function dismissEvidenceSetup(projectId: string): void {
  try {
    localStorage.setItem(`${DISMISS_PREFIX}${projectId}`, '1')
  } catch {
    // Ignore storage failures so the dialog never blocks.
  }
}

export function isEvidenceSetupSkipped(projectId: string): boolean {
  if (skippedProjects.has(projectId)) {
    return true
  }

  try {
    return sessionStorage.getItem(`${SKIP_PREFIX}${projectId}`) === '1'
  } catch {
    return false
  }
}

export function skipEvidenceSetup(projectId: string): void {
  skippedProjects.add(projectId)

  try {
    sessionStorage.setItem(`${SKIP_PREFIX}${projectId}`, '1')
  } catch {
    // In-memory set still remembers the skip for this session.
  }
}

/** Clears the in-memory skip cache (used in tests). */
export function resetEvidenceSetupSession(): void {
  skippedProjects.clear()
}

interface Props {
  projectId: string
  open: boolean
  onSkip: () => void
  onDontAskAgain: () => void
  onApplicationSaved: () => void
}

/**
 * One-time non-blocking prompt when a ticket reaches Testing or Code Review without a Browser QA application.
 * "Set up now" opens the existing QaApplicationForm directly.
 */
export function EvidenceSetupDialog({ projectId, open, onSkip, onDontAskAgain, onApplicationSaved }: Props) {
  const [step, setStep] = useState<'prompt' | 'form'>('prompt')
  const titleId = useId()
  const bodyId = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({
    open,
    onCancel: () => {
      setStep('prompt')
      onSkip()
    },
  })

  if (!open) {
    return null
  }

  const handleSkip = () => {
    setStep('prompt')
    onSkip()
  }

  const handleDontAsk = () => {
    setStep('prompt')
    onDontAskAgain()
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      {step === 'form' ? (
        <section
          ref={dialogRef}
          tabIndex={-1}
          role="dialog"
          aria-modal="true"
          aria-label="Set up Browser QA application"
          className="max-h-[85vh] w-full max-w-2xl overflow-y-auto rounded-dialog bg-card shadow-card-drag focus:outline-none"
        >
          <QaApplicationForm
            projectId={projectId}
            application={null}
            onSaved={() => {
              setStep('prompt')
              onApplicationSaved()
            }}
            onClose={handleSkip}
          />
        </section>
      ) : (
        <section
          ref={dialogRef}
          tabIndex={-1}
          role="dialog"
          aria-modal="true"
          aria-labelledby={titleId}
          aria-describedby={bodyId}
          className="flex w-full max-w-md flex-col gap-4 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
        >
          <div className="flex items-start justify-between gap-3">
            <div className="flex items-center gap-2">
              <Globe aria-hidden="true" className="size-5 shrink-0 text-primary" />
              <h2 id={titleId} className="text-title font-semibold text-foreground">
                Set up Evidence Verification
              </h2>
            </div>
            <Button variant="icon" aria-label="Close" onClick={handleSkip} className="-mt-1 -mr-1 size-8">
              <X aria-hidden="true" className="size-4" />
            </Button>
          </div>
          <p id={bodyId} className="text-ui text-muted-foreground">
            Add an application for Browser QA to check user behavior and capture screenshots. This is optional and never blocks your ticket.
          </p>
          <div className="flex flex-wrap items-center justify-end gap-2 pt-1">
            <Button variant="ghost" onClick={handleDontAsk}>
              Don&apos;t ask again
            </Button>
            <Button ref={initialFocusRef} variant="secondary" onClick={handleSkip}>
              Skip for now
            </Button>
            <Button variant="primary" onClick={() => setStep('form')}>
              Set up now
            </Button>
          </div>
        </section>
      )}
    </div>
  )
}
