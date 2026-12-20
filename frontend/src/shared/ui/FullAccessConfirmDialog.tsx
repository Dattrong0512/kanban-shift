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

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

/**
 * First-time-per-project confirmation before enabling Full access (D15).
 * Explains workspace-scoped autonomy and confirms always-denied Git and credential guardrails stay active.
 */
export function FullAccessConfirmDialog({ open, projectName = null, busy = false, onCancel, onConfirm }: Props) {
  const dialogRef = useRef<HTMLElement>(null)
  const cancelRef = useRef<HTMLButtonElement>(null)
  const onCancelRef = useRef(onCancel)
  const busyRef = useRef(busy)

  useEffect(() => {
    onCancelRef.current = onCancel
    busyRef.current = busy
  }, [onCancel, busy])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    cancelRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        if (!busyRef.current) {
          e.preventDefault()
          onCancelRef.current()
        }

        return
      }

      if (e.key !== 'Tab') {
        return
      }

      const container = dialogRef.current

      if (!container) {
        return
      }

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))

      if (focusable.length === 0) {
        e.preventDefault()
        container.focus()
        return
      }

      const first = focusable[0]!
      const last = focusable[focusable.length - 1]!
      const active = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = active !== null && container.contains(active)

      if (e.shiftKey) {
        if (!inside || active === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || active === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previousFocus && previousFocus.isConnected) {
        previousFocus.focus()
      }
    }
  }, [open])

  if (!open) {
    return null
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="full-access-dialog-title"
        aria-describedby="full-access-dialog-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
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
                Direct CLI deny rules and workspace sandbox boundaries still block{' '}
                <span className="font-mono text-[12px] text-foreground">git commit</span>,{' '}
                <span className="font-mono text-[12px] text-foreground">git push</span>,{' '}
                <span className="font-mono text-[12px] text-foreground">git merge</span>,{' '}
                <span className="font-mono text-[12px] text-foreground">git reset --hard</span>, branch changes, credential stores, and writes outside the
                ticket workspace. Use Ask every time or Auto-approve edits for host-level approval checks on wrapped shell commands.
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
