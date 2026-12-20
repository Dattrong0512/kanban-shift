import { useEffect, useRef } from 'react'
import { AlertTriangle, ShieldOff } from 'lucide-react'
import { Button } from '../../../shared/ui'
import type { BuiltInPermissionRule } from '../../workflow/permissionsApi'

interface DisableBuiltInRuleDialogProps {
  rule: BuiltInPermissionRule | null
  projectName: string
  busy?: boolean
  onCancel: () => void
  onConfirm: () => void
}

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

/**
 * Confirmation dialog required before turning OFF any built-in D15 denial rule (structured runs).
 * Explains the exact safety risk of the rule and defaults focus to Cancel.
 */
export function DisableBuiltInRuleDialog({
  rule,
  projectName,
  busy = false,
  onCancel,
  onConfirm,
}: DisableBuiltInRuleDialogProps) {
  const dialogRef = useRef<HTMLElement>(null)
  const cancelRef = useRef<HTMLButtonElement>(null)
  const onCancelRef = useRef(onCancel)
  const busyRef = useRef(busy)

  useEffect(() => {
    onCancelRef.current = onCancel
    busyRef.current = busy
  }, [onCancel, busy])

  useEffect(() => {
    if (!rule) {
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
  }, [rule])

  if (!rule) {
    return null
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="disable-builtin-rule-title"
        aria-describedby="disable-builtin-rule-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-danger" />
          <div className="flex flex-col gap-2">
            <h2 id="disable-builtin-rule-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Disable built-in denial rule?
            </h2>
            <div id="disable-builtin-rule-body" className="flex flex-col gap-2 text-[13px] leading-relaxed text-muted-foreground">
              <p className="font-semibold text-foreground">{rule.title}</p>
              <p>{rule.riskWarning ?? 'Disabling this built-in denial weakens safety guardrails for structured agent runs.'}</p>
              <p className="rounded-card border border-border bg-surface px-3 py-2 font-mono text-[12px] text-foreground">
                Covers: {rule.description}
              </p>
              <p>
                This change applies only to structured agent runs in <span className="font-medium text-foreground">{projectName}</span>. You can
                turn the rule back on at any time.
              </p>
            </div>
          </div>
        </div>

        <div className="flex justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            <ShieldOff aria-hidden="true" className="size-4" />
            <span>Disable rule</span>
          </Button>
        </div>
      </section>
    </div>
  )
}
