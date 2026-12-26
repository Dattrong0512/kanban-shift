import { useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import {
  ArrowLeft,
  ExternalLink,
  FileDown,
  FolderMinus,
  MoreHorizontal,
  Play,
  RefreshCw,
  Square,
  Terminal,
  Trash2,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { sanitizeJiraUrl } from '../../shared/ui/OpenInJiraLink'
import { columnLabel, type Column } from '../workflow/workflowApi'

interface Props {
  busy: boolean
  jiraUrl?: string | null
  canRefresh?: boolean
  canCancel?: boolean
  canRunTests?: boolean
  canExportPlan?: boolean
  canRemoveWorktree?: boolean
  moveBackTargets: Column[]
  onRefresh?: () => void
  onCancelStep?: () => void
  onRunTests?: () => void
  onExportPlan?: () => void
  onMoveBack?: (target: Column) => void
  onRemoveWorktree?: () => void
  onRemoveTicket?: () => void
  onCustomTerminalLaunch?: () => void
}

const ITEM_CLASS =
  'flex w-full cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-ui text-foreground transition-colors duration-150 ease-out hover:bg-muted focus-visible:bg-muted disabled:cursor-not-allowed disabled:opacity-50'

/** Keyboard-accessible ⋯ overflow menu for secondary ticket & workflow actions in the sticky header. */
export function TicketOverflowMenu({
  busy,
  jiraUrl,
  canRefresh = false,
  canCancel = false,
  canRunTests = false,
  canExportPlan = false,
  canRemoveWorktree = false,
  moveBackTargets,
  onRefresh,
  onCancelStep,
  onRunTests,
  onExportPlan,
  onMoveBack,
  onRemoveWorktree,
  onRemoveTicket,
  onCustomTerminalLaunch,
}: Props) {
  const [open, setOpen] = useState(false)
  const safeJiraUrl = sanitizeJiraUrl(jiraUrl)
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (!containerRef.current?.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  useEffect(() => {
    if (!open) {
      return
    }

    const first = menuRef.current?.querySelector<HTMLElement>('[role="menuitem"]:not([disabled])')
    first?.focus()
  }, [open])

  const closeAndReturnFocus = () => {
    setOpen(false)
    triggerRef.current?.focus()
  }

  const onMenuKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      closeAndReturnFocus()
      return
    }

    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') {
      return
    }

    const items = Array.from(menuRef.current?.querySelectorAll<HTMLElement>('[role="menuitem"]:not([disabled])') ?? [])

    if (items.length === 0) {
      return
    }

    event.preventDefault()
    const current = items.indexOf(document.activeElement as HTMLElement)

    if (event.key === 'Home') {
      items[0]?.focus()
      return
    }

    if (event.key === 'End') {
      items[items.length - 1]?.focus()
      return
    }

    const delta = event.key === 'ArrowDown' ? 1 : -1
    const next = current < 0 ? 0 : (current + delta + items.length) % items.length
    items[next]?.focus()
  }

  const runAction = (fn?: () => void) => {
    setOpen(false)
    fn?.()
  }

  return (
    <div ref={containerRef} className="relative">
      <Button
        ref={triggerRef}
        variant="icon"
        aria-label="More actions"
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen((o) => !o)}
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </Button>

      {open && (
        <div
          ref={menuRef}
          role="menu"
          aria-label="Ticket actions"
          onKeyDown={onMenuKeyDown}
          className="absolute right-0 z-30 mt-1.5 w-56 rounded-card border border-border bg-card p-1.5 shadow-card-drag"
        >
          {canRefresh && onRefresh && (
            <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onRefresh)} className={ITEM_CLASS}>
              <RefreshCw aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Refresh from Jira</span>
            </button>
          )}

          {safeJiraUrl && (
            <a
              role="menuitem"
              href={safeJiraUrl}
              target="_blank"
              rel="noreferrer noopener"
              onClick={() => setOpen(false)}
              className={ITEM_CLASS}
            >
              <ExternalLink aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Open in Jira</span>
            </a>
          )}

          {canCancel && onCancelStep && (
            <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onCancelStep)} className={ITEM_CLASS}>
              <Square aria-hidden="true" className="size-4 shrink-0 text-danger" />
              <span>Cancel step</span>
            </button>
          )}

          {canRunTests && onRunTests && (
            <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onRunTests)} className={ITEM_CLASS}>
              <Play aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Run tests</span>
            </button>
          )}

          {canExportPlan && onExportPlan && (
            <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onExportPlan)} className={ITEM_CLASS}>
              <FileDown aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Export plan</span>
            </button>
          )}

          {onCustomTerminalLaunch && (
            <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onCustomTerminalLaunch)} className={ITEM_CLASS}>
              <Terminal aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Custom launch…</span>
            </button>
          )}

          {moveBackTargets.length > 0 && onMoveBack && (
            <div role="group" aria-label="Move back to" className="mt-1 border-t border-border pt-1">
              <p className="px-2.5 py-1 text-meta font-semibold text-muted-foreground">Move back to…</p>
              {moveBackTargets.map((target) => (
                <button
                  key={target}
                  type="button"
                  role="menuitem"
                  disabled={busy}
                  aria-label={`Move back to ${columnLabel(target)}`}
                  onClick={() => runAction(() => onMoveBack(target))}
                  className={ITEM_CLASS}
                >
                  <ArrowLeft aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                  <span>{columnLabel(target)}</span>
                </button>
              ))}
            </div>
          )}

          {(canRemoveWorktree || onRemoveTicket) && (
            <div className="mt-1 border-t border-border pt-1">
              {canRemoveWorktree && onRemoveWorktree && (
                <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onRemoveWorktree)} className={ITEM_CLASS}>
                  <FolderMinus aria-hidden="true" className="size-4 shrink-0 text-warning" />
                  <span>Remove worktree</span>
                </button>
              )}

              {onRemoveTicket && (
                <button type="button" role="menuitem" disabled={busy} onClick={() => runAction(onRemoveTicket)} className={ITEM_CLASS}>
                  <Trash2 aria-hidden="true" className="size-4 shrink-0 text-danger" />
                  <span>Remove from board</span>
                </button>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  )
}
