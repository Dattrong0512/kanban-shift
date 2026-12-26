import { Loader2 } from 'lucide-react'
import { desktop, type DesktopUpdate } from '../../lib/desktop'
import { Button, Card, CardHeader, CardTitle } from '../../shared/ui'
import { formatVersion } from '../system/useAppUpdate'
import { checkDesktopUpdate, installDesktopUpdate, useDesktopUpdate } from '../system/useDesktopUpdate'

function updateText(update: DesktopUpdate, busy: readonly string[]): string {
  if (busy.length > 0) {
    return `The update waits for ${busy.join(', ')}.`
  }

  switch (update.state) {
    case 'checking':
      return 'Looking for an update…'
    case 'available':
      return `${formatVersion(update.version)} is available.`
    case 'downloading':
      return `Downloading ${formatVersion(update.version)}: ${update.percent}%`
    case 'ready':
      return `${formatVersion(update.version)} is ready to install.`
    case 'failed':
      return update.message
    case 'unsupported':
      return 'This copy cannot update itself. Get new versions from the release page.'
    default:
      return 'No update found.'
  }
}

/** Only in KanbanShift Desktop. */
export function DesktopSettings() {
  const app = desktop()
  const { update, installing, busy } = useDesktopUpdate()

  if (!app) {
    return null
  }

  const canInstall = update.state === 'available' || update.state === 'ready'
  const working = installing || update.state === 'checking' || update.state === 'downloading'

  return (
    <Card as="section" aria-label="KanbanShift Desktop" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>KanbanShift Desktop</CardTitle>
          <p className="text-ui text-muted-foreground">
            Closing the window does not stop your agents. To stop KanbanShift, use its icon in the {app.platform === 'darwin' ? 'menu bar' : 'system tray'}.
          </p>
        </div>
      </CardHeader>
      <div className="flex flex-wrap items-center gap-3 p-4">
        <div className="min-w-0 flex-1">
          <p className="text-ui font-medium text-foreground">Version {app.version}</p>
          <p role="status" className="text-ui text-muted-foreground">
            {updateText(update, busy)}
          </p>
        </div>
        {update.state !== 'unsupported' && (
          <Button variant={canInstall ? 'primary' : 'secondary'} disabled={working} onClick={canInstall ? installDesktopUpdate : checkDesktopUpdate}>
            {working && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
            {canInstall ? 'Restart and update' : 'Check for updates'}
          </Button>
        )}
      </div>
    </Card>
  )
}
