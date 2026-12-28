import { ExternalLink, Loader2 } from 'lucide-react'
import { desktop, type DesktopUpdate, type UpdateMode } from '../../lib/desktop'
import type { TranslationKey } from '../../lib/i18n'
import { useT, type TranslateFn } from '../../lib/useLanguage'
import { Button, Card, CardHeader, CardTitle } from '../../shared/ui'
import { checkDesktopUpdate, installDesktopUpdate, setDesktopUpdateMode, useDesktopUpdate } from '../system/useDesktopUpdate'

const RELEASES = 'https://github.com/Dattrong0512/kanban-shift/releases'

const MODES: readonly { id: UpdateMode; labelKey: TranslationKey; textKey: TranslationKey }[] = [
  { id: 'check', labelKey: 'settings.updates.mode.check', textKey: 'settings.updates.mode.checkDesc' },
  { id: 'install', labelKey: 'settings.updates.mode.install', textKey: 'settings.updates.mode.installDesc' },
  { id: 'off', labelKey: 'settings.updates.mode.off', textKey: 'settings.updates.mode.offDesc' },
]

function textOf(update: DesktopUpdate, t: TranslateFn): string {
  switch (update.state) {
    case 'checking':
      return t('settings.updates.status.checking')
    case 'available':
      return t('settings.updates.status.available', { version: update.version })
    case 'downloading':
      return t('settings.updates.status.downloading', { version: update.version, percent: update.percent })
    case 'ready':
      return t('settings.updates.status.ready', { version: update.version })
    case 'waiting':
      return t('settings.updates.status.waiting', { version: update.version, busy: update.busy.join(', ') })
    case 'installing':
      return t('settings.updates.status.installing', { version: update.version })
    case 'failed':
      return update.message
    case 'unsupported':
      return t('settings.updates.status.unsupported')
    default:
      return t('settings.updates.status.none')
  }
}

export function UpdatesSettings() {
  const t = useT()
  const app = desktop()
  const { update, mode } = useDesktopUpdate()

  const releaseLink = (
    <a href={RELEASES} target="_blank" rel="noreferrer noopener" className="inline-flex items-center gap-1 text-ui text-link hover:underline">
      {t('settings.updates.changelog')}
      <ExternalLink aria-hidden="true" className="size-3" />
    </a>
  )

  if (!app) {
    return (
      <Card as="section" aria-label={t('settings.updates.title')} padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>{t('settings.updates.title')}</CardTitle>
            <p className="text-ui text-muted-foreground">{t('settings.updates.desktopOnly')}</p>
          </div>
          {releaseLink}
        </CardHeader>
      </Card>
    )
  }

  const canInstall = update.state === 'ready' || (update.state === 'available' && !update.manual)
  const working = update.state === 'checking' || update.state === 'downloading' || update.state === 'installing' || update.state === 'waiting'

  return (
    <Card as="section" aria-label={t('settings.updates.title')} padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>{t('settings.updates.title')}</CardTitle>
          <p className="text-ui text-muted-foreground">{t('settings.updates.description')}</p>
        </div>
      </CardHeader>
      <div className="flex flex-col gap-4 p-4">
        <div role="radiogroup" aria-label={t('settings.updates.modesAria')} className="flex flex-col gap-1">
          {MODES.map(({ id, labelKey, textKey }) => {
            const label = t(labelKey)
            return (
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
                <span className="w-16 shrink-0 font-medium text-foreground">{label}</span>
                <span className="text-muted-foreground">{t(textKey)}</span>
              </label>
            )
          })}
        </div>
        <div className="flex flex-wrap items-center gap-3 border-t border-border pt-4">
          <div className="min-w-0 flex-1">
            <p className="text-ui font-medium text-foreground">{t('settings.updates.version', { version: app.version })}</p>
            <p role="status" className="text-ui text-muted-foreground">
              {textOf(update, t)}
            </p>
          </div>
          {releaseLink}
          {update.state !== 'unsupported' && (
            <Button variant={canInstall ? 'primary' : 'secondary'} disabled={working} onClick={canInstall ? installDesktopUpdate : checkDesktopUpdate}>
              {working && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
              {canInstall ? t('settings.updates.updateAndRestart') : t('settings.updates.checkNow')}
            </Button>
          )}
        </div>
      </div>
    </Card>
  )
}
