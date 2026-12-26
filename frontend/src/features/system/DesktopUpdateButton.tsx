import { AlertTriangle, ArrowUpCircle, Loader2 } from 'lucide-react'
import type { DesktopUpdate } from '../../lib/desktop'
import { Button } from '../../shared/ui/Button'
import { checkDesktopUpdate, forgetBusySteps, installDesktopUpdate, useDesktopUpdate } from './useDesktopUpdate'

function labelOf(update: DesktopUpdate, installing: boolean): { text: string; title: string } | null {
  switch (update.state) {
    case 'available':
      return installing ? { text: 'Updating…', title: 'Preparing the update' } : { text: 'Update', title: `Install KanbanShift ${update.version}` }
    case 'downloading':
      return { text: `${update.percent}%`, title: `Downloading KanbanShift ${update.version}` }
    case 'ready':
      return installing
        ? { text: 'Restarting…', title: 'Restarting to install the update' }
        : { text: 'Restart to update', title: `Restart and install KanbanShift ${update.version}` }
    case 'failed':
      return { text: 'Update failed', title: update.message }
    default:
      return null
  }
}

/** The update of KanbanShift Desktop. It is hidden while there is nothing to do. */
export function DesktopUpdateButton() {
  const { update, installing, busy } = useDesktopUpdate()
  const label = labelOf(update, installing)

  if (!label) {
    return null
  }

  const working = installing || update.state === 'downloading'
  const failed = update.state === 'failed'
  const Icon = working ? Loader2 : failed ? AlertTriangle : ArrowUpCircle

  return (
    <div className="relative">
      <button
        type="button"
        title={label.title}
        aria-label={`${label.text}. ${label.title}`}
        disabled={working}
        onClick={failed ? checkDesktopUpdate : installDesktopUpdate}
        className={`inline-flex h-5 shrink-0 cursor-pointer items-center gap-1.5 rounded-pill border px-2 text-meta font-medium disabled:cursor-wait ${
          failed ? 'border-border bg-card text-danger' : 'border-primary/35 bg-primary/10 text-primary hover:bg-primary/20'
        }`}
      >
        <Icon aria-hidden="true" className={`size-3.5 shrink-0 ${working ? 'animate-spin motion-reduce:animate-none' : ''}`} />
        <span>{label.text}</span>
      </button>

      {busy.length > 0 && (
        <div role="alert" className="absolute bottom-full right-0 z-50 mb-2 w-72 rounded-card border border-border bg-card p-3 text-ui shadow-card-drag">
          <p className="font-medium text-foreground">The update waits for a workflow step.</p>
          <ul className="mt-1.5 flex flex-col gap-1 text-muted-foreground">
            {busy.map((step) => (
              <li key={step}>{step}</li>
            ))}
          </ul>
          <div className="mt-3 flex justify-end gap-2">
            <Button variant="ghost" className="h-7 px-2 text-meta" onClick={forgetBusySteps}>
              Later
            </Button>
            <Button variant="secondary" className="h-7 px-2 text-meta" onClick={installDesktopUpdate}>
              Try again
            </Button>
          </div>
        </div>
      )}
    </div>
  )
}
