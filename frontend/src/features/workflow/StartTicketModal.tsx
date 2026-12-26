import { useEffect, useId, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Rocket, X } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { apiErrorMessage } from '../../lib/api'
import { saveTicketApprovalMode } from '../chat/chatApi'
import { getTicket, refreshTicket } from '../jira/jiraApi'
import { startTicket, type Column, type StartTicketBody, type Workflow } from './workflowApi'
import { StartTicketForm } from './StartTicketForm'

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

export interface StartTicketModalProps {
  open: boolean
  projectId: string
  ticketId: string
  ticketKey: string
  ticketTitle?: string
  jiraConnected?: boolean
  targetColumn?: Column
  defaultOpenTerminal?: boolean
  /** Why the ticket needs its workspace set up again. */
  reason?: string | null
  onClose: () => void
  onTicketRefreshed?: () => void
  onStarted?: (workflow: Workflow, startedWith: StartTicketBody) => void
}

/**
 * Centered Setup Gate modal for unconfigured Backlog tickets.
 * Blocks moving, running, or opening a terminal until the user picks agents, workspace, and branch options.
 */
export function StartTicketModal({
  open,
  projectId,
  ticketId,
  ticketKey,
  ticketTitle,
  jiraConnected = false,
  targetColumn,
  defaultOpenTerminal = true,
  reason = null,
  onClose,
  onTicketRefreshed,
  onStarted,
}: StartTicketModalProps) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(reason)
  const [healedTitle, setHealedTitle] = useState<{ ticketId: string; title: string } | null>(null)
  const [previewRefreshKey, setPreviewRefreshKey] = useState(0)
  const titleId = useId()
  const dialogRef = useRef<HTMLElement>(null)
  const onCloseRef = useRef(onClose)
  const onTicketRefreshedRef = useRef(onTicketRefreshed)
  const busyRef = useRef(busy)
  const autoHealedRef = useRef<Set<string>>(new Set())

  useEffect(() => {
    onCloseRef.current = onClose
    onTicketRefreshedRef.current = onTicketRefreshed
    busyRef.current = busy
  }, [onClose, onTicketRefreshed, busy])

  // Auto-heal Backlog tickets imported before v0.4.1 whose stored title is still just the issueKey.
  useEffect(() => {
    if (!open || !jiraConnected || !ticketTitle) {
      return undefined
    }

    if (ticketTitle.trim() !== ticketKey.trim()) {
      return undefined
    }

    if (autoHealedRef.current.has(ticketId)) {
      return undefined
    }

    autoHealedRef.current.add(ticketId)
    let cancelled = false

    refreshTicket(ticketId)
      .then(() => getTicket(ticketId).catch(() => null))
      .then((detail) => {
        if (cancelled) {
          return
        }

        if (detail?.title && detail.title.trim() !== ticketKey.trim()) {
          setHealedTitle({ ticketId, title: detail.title })
        }

        setPreviewRefreshKey((n) => n + 1)
        onTicketRefreshedRef.current?.()
      })
      .catch(() => {
        // Silent best-effort auto-heal; never block setup if Jira is unreachable.
      })

    return () => {
      cancelled = true
    }
  }, [open, jiraConnected, ticketId, ticketKey, ticketTitle])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    dialogRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      // The confirmation on top of the form handles its own keys.
      if (dialogRef.current?.querySelector('[role="alertdialog"]')) {
        return
      }

      if (e.key === 'Escape') {
        if (e.defaultPrevented) {
          return
        }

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
      if (body.approvalMode) {
        await saveTicketApprovalMode(ticketId, body.codeProvider, body.approvalMode)
      }

      const next = await startTicket(ticketId, body)
      onStarted?.(next, body)
      onClose()
      return true
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not start the ticket.'))
      return false
    } finally {
      setBusy(false)
    }
  }

  const displayTitle = healedTitle?.ticketId === ticketId ? healedTitle.title : ticketTitle

  return createPortal(
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-scrim p-4 backdrop-blur-[1px]"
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
        className="flex max-h-[90dvh] w-full max-w-5xl flex-col overflow-hidden rounded-dialog border border-border bg-card shadow-card-drag focus:outline-none"
      >
        <div className="flex shrink-0 items-start gap-2.5 border-b border-border px-5 py-4">
          <Rocket aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <div className="flex min-w-0 flex-1 flex-col gap-0.5">
            <h2 id={titleId} className="font-serif text-title font-medium leading-snug text-foreground">
              Start <span className="font-mono text-body">{ticketKey}</span>
            </h2>
            {displayTitle && (
              <p
                className="line-clamp-2 text-ui text-muted-foreground"
                title={displayTitle}
              >
                {displayTitle}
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

        <StartTicketForm
          projectId={projectId}
          ticketId={ticketId}
          busy={busy}
          embedded
          previewRefreshKey={previewRefreshKey}
          startError={error}
          defaultOpenTerminal={defaultOpenTerminal}
          targetColumn={targetColumn}
          onStart={handleStart}
          onCancel={onClose}
          onClearStartError={() => setError(null)}
        />
      </section>
    </div>,
    document.body,
  )
}
