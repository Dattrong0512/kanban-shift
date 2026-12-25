import { useEffect, useRef, useState } from 'react'
import { AlertTriangle, Check, Lock } from 'lucide-react'
import type { ApprovalMode } from '../agents/approvals'

export interface PermissionModePopoverProps {
  mode: ApprovalMode
  readOnlyLocked?: boolean
  readOnlyReason?: string
  supportsFullAccess?: boolean
  disabled?: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  onSelect: (mode: ApprovalMode) => void
}

function triggerLabelFor(mode: ApprovalMode, readOnlyLocked: boolean): string {
  if (readOnlyLocked || mode === 'readOnly') {
    return 'Read-only'
  }

  if (mode === 'autoEdits') {
    return 'Auto'
  }

  if (mode === 'fullAccess') {
    return 'Full access'
  }

  return 'Manual'
}

/**
 * Permission mode popover (`Manual` / `Auto`, plus optional `Full access` behind D15 confirmation).
 * Maps cleanly to KanbanShift backend ApprovalMode: Manual -> `ask`, Auto -> `autoEdits`, Full access -> `fullAccess`.
 */
export function PermissionModePopover({
  mode,
  readOnlyLocked = false,
  readOnlyReason = 'Ask intent runs read-only without mutating files or workflow state.',
  supportsFullAccess = true,
  disabled = false,
  open: controlledOpen,
  onOpenChange,
  onSelect,
}: PermissionModePopoverProps) {
  const [uncontrolledOpen, setUncontrolledOpen] = useState(false)
  const open = controlledOpen !== undefined ? controlledOpen : uncontrolledOpen
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  const setOpen = (next: boolean) => {
    if (controlledOpen === undefined) {
      setUncontrolledOpen(next)
    }

    onOpenChange?.(next)
  }

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  })

  const label = triggerLabelFor(mode, readOnlyLocked)

  if (readOnlyLocked) {
    return (
      <span
        aria-label="Permission mode: Read-only"
        title={readOnlyReason}
        className="inline-flex h-7 items-center gap-1 rounded-[8px] px-2 text-meta font-medium text-muted-foreground"
      >
        <Lock aria-hidden="true" className="size-3 shrink-0" />
        <span>Read-only</span>
      </span>
    )
  }

  const pick = (next: ApprovalMode) => {
    setOpen(false)
    onSelect(next)
    triggerRef.current?.focus()
  }

  return (
    <div ref={containerRef} className="relative">
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={`Permission mode: ${label}`}
        onClick={() => setOpen(!open)}
        className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-[8px] px-2 text-meta font-medium transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50 ${
          open ? 'bg-muted text-foreground' : 'text-foreground'
        }`}
      >
        {mode === 'fullAccess' && <AlertTriangle aria-hidden="true" className="size-3 shrink-0 text-warning" />}
        <span>{label}</span>
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Permission mode"
          className="absolute bottom-full left-0 z-40 mb-2 w-[304px] max-w-[calc(100vw-24px)] rounded-[16px] border border-border bg-card p-2 shadow-card-drag"
        >
          <p className="px-2.5 pt-1 pb-1.5 text-meta font-medium text-muted-foreground">Permission mode</p>

          <div role="radiogroup" aria-label="Permission mode choices" className="flex flex-col gap-1">
            <button
              type="button"
              role="radio"
              aria-checked={mode === 'ask'}
              onClick={() => pick('ask')}
              className={`flex w-full cursor-pointer items-start justify-between gap-3 rounded-[10px] px-2.5 py-2 text-left transition-colors duration-150 hover:bg-muted ${
                mode === 'ask' ? 'bg-muted' : ''
              }`}
            >
              <span className="flex flex-col gap-0.5">
                <span className="text-ui font-medium text-foreground">Manual</span>
                <span className="text-meta leading-snug text-muted-foreground">
                  Asks before using new tools or editing workspace files.
                </span>
              </span>
              {mode === 'ask' && <Check aria-hidden="true" className="mt-1 size-4 shrink-0 text-primary" />}
            </button>

            <button
              type="button"
              role="radio"
              aria-checked={mode === 'autoEdits'}
              onClick={() => pick('autoEdits')}
              className={`flex w-full cursor-pointer items-start justify-between gap-3 rounded-[10px] px-2.5 py-2 text-left transition-colors duration-150 hover:bg-muted ${
                mode === 'autoEdits' ? 'bg-muted' : ''
              }`}
            >
              <span className="flex flex-col gap-0.5">
                <span className="text-ui font-medium text-foreground">Auto</span>
                <span className="text-meta leading-snug text-muted-foreground">
                  Runs edits on its own and pauses to ask if anything looks unsafe.
                </span>
              </span>
              {mode === 'autoEdits' && <Check aria-hidden="true" className="mt-1 size-4 shrink-0 text-primary" />}
            </button>

            {supportsFullAccess && (
              <div className="mt-1 border-t border-border pt-1">
                <button
                  type="button"
                  role="radio"
                  aria-checked={mode === 'fullAccess'}
                  onClick={() => pick('fullAccess')}
                  className={`flex w-full cursor-pointer items-start justify-between gap-3 rounded-[10px] px-2.5 py-2 text-left transition-colors duration-150 hover:bg-muted ${
                    mode === 'fullAccess' ? 'bg-muted' : ''
                  }`}
                >
                  <span className="flex flex-col gap-0.5">
                    <span className="inline-flex items-center gap-1.5 text-ui font-medium text-foreground">
                      <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                      <span>Full access</span>
                    </span>
                    <span className="text-meta leading-snug text-muted-foreground">
                      Runs workspace edits and commands without prompts. Git guardrails stay on.
                    </span>
                  </span>
                  {mode === 'fullAccess' && <Check aria-hidden="true" className="mt-1 size-4 shrink-0 text-primary" />}
                </button>
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  )
}
