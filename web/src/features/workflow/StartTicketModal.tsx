import { useEffect, useId, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Rocket, X, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { InlineCodeText } from '../../components/InlineCodeText'
import { apiErrorMessage } from '../../lib/api'
import { startTicket, type StartTicketBody, type Workflow } from '../../lib/workflow'
import { StartTicketForm } from './StartTicketForm'

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

export interface StartTicketModalProps {
  open: boolean
  projectId: string
  ticketId: string
  ticketKey: string
  ticketTitle?: string
  onClose: () => void
  onStarted?: (workflow: Workflow) => void
}

/**
 * Centered Setup Gate modal for unconfigured Backlog tickets.
 * Blocks moving, running, or opening a terminal until the user picks agents and workspace options.
 */
export function StartTicketModal({
  open,
  projectId,
  ticketId,
  ticketKey,
  ticketTitle,
  onClose,
  onStarted,
}: StartTicketModalProps) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const titleId = useId()
  const dialogRef = useRef<HTMLElement>(null)
  const onCloseRef = useRef(onClose)
  const busyRef = useRef(busy)

  useEffect(() => {
    onCloseRef.current = onClose
    busyRef.current = busy
  }, [onClose, busy])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    dialogRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        if (!busyRef.current) {
          e.preventDefault()
          onCloseRef.current()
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
      const activeEl = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = activeEl !== null && container.contains(activeEl)

      if (e.shiftKey) {
        if (!inside || activeEl === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || activeEl === last) {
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

  const handleStart = async (body: StartTicketBody): Promise<boolean> => {
    if (busy) {
      return false
    }

    setBusy(true)
    setError(null)

    try {
      const next = await startTicket(ticketId, body)
      onStarted?.(next)
      onClose()
      return true
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not start the ticket.'))
      return false
    } finally {
      setBusy(false)
    }
  }

  return createPortal(
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget && !busy) {
          onClose()
        }
      }}
    >
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex max-h-[90vh] w-full max-w-lg flex-col gap-4 overflow-y-auto rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-2.5">
          <Rocket aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <div className="flex min-w-0 flex-1 flex-col gap-0.5">
            <h2 id={titleId} className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Set up <span className="font-mono text-[16px]">{ticketKey}</span>
            </h2>
            {ticketTitle && (
              <p className="line-clamp-2 text-[13px] text-muted-foreground" title={ticketTitle}>
                {ticketTitle}
              </p>
            )}
          </div>
          <Button
            variant="icon"
            aria-label="Close setup dialog"
            disabled={busy}
            onClick={onClose}
            className="size-8 shrink-0"
          >
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        {error && (
          <p role="alert" className="flex items-start gap-1.5 text-[12.5px] text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>
              <InlineCodeText text={error} />
            </span>
          </p>
        )}

        <StartTicketForm
          projectId={projectId}
          ticketId={ticketId}
          busy={busy}
          embedded
          onStart={handleStart}
          onCancel={onClose}
        />
      </section>
    </div>,
    document.body,
  )
}
