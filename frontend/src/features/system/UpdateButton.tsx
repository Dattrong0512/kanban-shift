import { useEffect, useRef, useState } from 'react'
import { AlertTriangle, ArrowUpCircle, Clock, Download, ExternalLink, Loader2 } from 'lucide-react'
import { desktop, type DesktopUpdate } from '../../lib/desktop'
import { Button } from '../../shared/ui/Button'
import { checkDesktopUpdate, installDesktopUpdate, isPostponed, postponeDesktopUpdate, useDesktopUpdate } from './useDesktopUpdate'

function labelOf(update: DesktopUpdate): string | null {
  switch (update.state) {
    case 'available':
    case 'ready':
      return 'Update available'
    case 'downloading':
      return `Updating ${update.percent}%`
    case 'waiting':
      return 'Update waits'
    case 'installing':
      return 'Restarting…'
    case 'failed':
      return 'Update failed'
    case 'checking':
      return 'Checking for updates…'
    default:
      return null
  }
}

/** The desktop update shortcut and current update state. */
export function UpdateButton() {
  const { update, mode, later } = useDesktopUpdate()
  const [open, setOpen] = useState(false)
  const box = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const label = isPostponed({ update, later }) ? null : labelOf(update)
  const shown = open && mode !== null && update.state !== 'unsupported'

  useEffect(() => {
    if (!shown) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (!box.current?.contains(event.target as Node)) {
        setOpen(false)
      }
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.stopPropagation()
        setOpen(false)
        trigger.current?.focus()
      }
    }
    window.addEventListener('mousedown', onMouseDown)
    window.addEventListener('keydown', onKeyDown, true)
    return () => {
      window.removeEventListener('mousedown', onMouseDown)
      window.removeEventListener('keydown', onKeyDown, true)
    }
  }, [shown])

  if (!desktop() || mode === null || update.state === 'unsupported') {
    return null
  }

  const working = update.state === 'checking' || update.state === 'downloading' || update.state === 'installing'
  const failed = update.state === 'failed'
  const Icon = working ? Loader2 : failed ? AlertTriangle : update.state === 'waiting' ? Clock : ArrowUpCircle
  const available = label !== null && (update.state === 'available' || update.state === 'ready')
  const accessibleLabel = label ?? 'Check for updates'

  return (
    <div ref={box} className="relative inline-flex items-center">
      <button
        ref={trigger}
        type="button"
        aria-label={accessibleLabel}
        title={accessibleLabel}
        aria-haspopup="dialog"
        aria-expanded={shown}
        onClick={() => {
          if (!shown && update.state === 'none') {
            checkDesktopUpdate()
          }
          setOpen((prev) => !prev)
        }}
        className={`relative inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded-control hover:bg-muted ${failed ? 'text-danger' : label ? 'text-brand-text' : 'text-muted-foreground'}`}
      >
        <Icon aria-hidden="true" className={`size-3.5 shrink-0 ${working ? 'animate-spin motion-reduce:animate-none' : ''}`} />
        {available && <span aria-hidden="true" className="absolute right-0 top-0 size-1.5 rounded-full bg-link ring-1 ring-surface" />}
      </button>
      <span aria-live="polite" className="sr-only">
        {available && 'version' in update ? `KanbanShift ${update.version} is available.` : ''}
      </span>
      {shown && (
        <div role="dialog" aria-label="Update" className="absolute bottom-full right-0 z-50 mb-1.5 w-80 rounded-card border border-border bg-card p-3 text-ui shadow-card-drag">
          <UpdateNotice update={update} onClose={() => setOpen(false)} />
        </div>
      )}
    </div>
  )
}

function UpdateNotice({ update, onClose }: { update: DesktopUpdate; onClose: () => void }) {
  if (update.state === 'failed') {
    return (
      <>
        <p role="alert" className="text-foreground">
          {update.message}
        </p>
        <div className="mt-3 flex justify-end gap-2">
          <Button variant="ghost" className="h-7" onClick={onClose}>
            Close
          </Button>
          <Button className="h-7" onClick={checkDesktopUpdate}>
            Try again
          </Button>
        </div>
      </>
    )
  }

  if (!('version' in update)) {
    return (
      <p role="status" className="text-muted-foreground">
        {update.state === 'checking' ? 'Checking for updates…' : 'KanbanShift is up to date.'}
      </p>
    )
  }

  const manual = update.state === 'available' && update.manual
  const canStart = update.state === 'available' || update.state === 'ready'

  return (
    <>
      <p className="font-medium text-foreground">KanbanShift {update.version}</p>
      {update.state === 'waiting' ? (
        <div role="status" className="mt-1 text-muted-foreground">
          <p>The update starts when this work is done:</p>
          <ul className="mt-1.5 flex max-h-40 flex-col gap-1 overflow-y-auto text-foreground">
            {update.busy.map((work) => (
              <li key={work} className="truncate" title={work}>
                {work}
              </li>
            ))}
          </ul>
        </div>
      ) : (
        <p className="mt-1 text-muted-foreground">
          {manual ? 'This copy cannot replace itself. Load the new version from the release page.' : 'Agents in a terminal go on. The update waits for running work.'}
        </p>
      )}
      <div className="mt-3 flex items-center gap-2">
        <a href={update.url} target="_blank" rel="noreferrer noopener" className="mr-auto inline-flex items-center gap-1 text-link hover:underline">
          View changelog
          <ExternalLink aria-hidden="true" className="size-3" />
        </a>
        {(canStart || update.state === 'waiting') && (
          <Button
            variant="ghost"
            className="h-7"
            onClick={() => {
              postponeDesktopUpdate(update.version)
              onClose()
            }}
          >
            Later
          </Button>
        )}
        {manual && (
          <a
            href={update.url}
            target="_blank"
            rel="noreferrer noopener"
            className="inline-flex h-7 items-center gap-1.5 rounded-control bg-primary px-3 font-medium text-primary-foreground hover:opacity-90"
          >
            <Download aria-hidden="true" className="size-3.5" />
            Download
          </a>
        )}
        {canStart && !manual && (
          <Button variant="primary" className="h-7" onClick={installDesktopUpdate}>
            Update &amp; Restart
          </Button>
        )}
      </div>
    </>
  )
}
