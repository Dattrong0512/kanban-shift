import { ExternalLink, Loader2 } from 'lucide-react'
import { desktop, type DesktopUpdate, type UpdateMode } from '../../lib/desktop'
import { Button, Card, CardHeader, CardTitle } from '../../shared/ui'
import { checkDesktopUpdate, installDesktopUpdate, setDesktopUpdateMode, useDesktopUpdate } from '../system/useDesktopUpdate'

const RELEASES = 'https://github.com/Dattrong0512/kanban-shift/releases'

const MODES: readonly { id: UpdateMode; label: string; text: string }[] = [
  { id: 'check', label: 'Check', text: 'Look for new versions and tell me.' },
  { id: 'install', label: 'Install', text: 'Load new versions and install them when I quit.' },
  { id: 'off', label: 'Off', text: 'Look only when I ask.' },
]

function textOf(update: DesktopUpdate): string {
  switch (update.state) {
    case 'checking':
      return 'Looking for an update…'
    case 'available':
      return `${update.version} is available.`
    case 'downloading':
      return `Loading ${update.version}: ${update.percent}%`
    case 'ready':
      return `${update.version} is ready to install.`
    case 'waiting':
      return `${update.version} waits for ${update.busy.join(', ')}.`
    case 'installing':
      return `Restarting to install ${update.version}…`
    case 'failed':
      return update.message
    case 'unsupported':
      return 'Only an installed copy can update itself.'
    default:
      return 'No newer version is known.'
  }
}

const RELEASE_LINK = (
  <a href={RELEASES} target="_blank" rel="noreferrer noopener" className="inline-flex items-center gap-1 text-ui text-link hover:underline">
    View changelog
    <ExternalLink aria-hidden="true" className="size-3" />
  </a>
)

export function UpdatesSettings() {
  const app = desktop()
  const { update, mode } = useDesktopUpdate()

  if (!app) {
    return (
      <Card as="section" aria-label="Updates" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Updates</CardTitle>
            <p className="text-ui text-muted-foreground">KanbanShift Desktop installs updates. Open its window to change this.</p>
          </div>
          {RELEASE_LINK}
        </CardHeader>
      </Card>
    )
  }

  const canInstall = update.state === 'ready' || (update.state === 'available' && !update.manual)
  const working = update.state === 'checking' || update.state === 'downloading' || update.state === 'installing' || update.state === 'waiting'

  return (
    <Card as="section" aria-label="Updates" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Updates</CardTitle>
          <p className="text-ui text-muted-foreground">Agents in a terminal go on during an update. A running workflow is never interrupted: the update waits.</p>
        </div>
      </CardHeader>
      <div className="flex flex-col gap-4 p-4">
        <div role="radiogroup" aria-label="New versions" className="flex flex-col gap-1">
          {MODES.map(({ id, label, text }) => (
            <label key={id} className={`flex cursor-pointer items-baseline gap-2.5 rounded-control px-2 py-1.5 text-ui ${mode === id ? 'bg-muted' : 'hover:bg-muted/60'}`}>
              <input
                type="radio"
                name="update-mode"
                aria-label={label}
                checked={mode === id}
                disabled={mode === null}
                onChange={() => setDesktopUpdateMode(id)}
                className="translate-y-0.5 accent-primary"
              />
              <span className="w-14 shrink-0 font-medium text-foreground">{label}</span>
              <span className="text-muted-foreground">{text}</span>
            </label>
          ))}
        </div>
        <div className="flex flex-wrap items-center gap-3 border-t border-border pt-4">
          <div className="min-w-0 flex-1">
            <p className="text-ui font-medium text-foreground">Version {app.version}</p>
            <p role="status" className="text-ui text-muted-foreground">
              {textOf(update)}
            </p>
          </div>
          {RELEASE_LINK}
          {update.state !== 'unsupported' && (
            <Button variant={canInstall ? 'primary' : 'secondary'} disabled={working} onClick={canInstall ? installDesktopUpdate : checkDesktopUpdate}>
              {working && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
              {canInstall ? 'Update & Restart' : 'Check now'}
            </Button>
          )}
        </div>
      </div>
    </Card>
  )
}
