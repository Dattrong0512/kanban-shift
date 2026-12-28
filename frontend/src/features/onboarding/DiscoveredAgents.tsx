import { useState } from 'react'
import { CheckCircle2, CircleDashed, Download, RefreshCw } from 'lucide-react'
import { api, apiErrorMessage } from '../../lib/api'
import { useT } from '../../lib/useLanguage'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { checkAdditionalProviders, isProviderChecking, isProviderReady, refreshProvider, type AdditionalCliReadiness, type ProviderKind, type ProviderStatus } from '../providers/providerApi'

interface Props {
  providers: ProviderStatus[]
  extra: AdditionalCliReadiness[]
  reload: () => void
}

export function DiscoveredAgents({ providers, extra, reload }: Props) {
  const t = useT()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState('')
  const rows = [
    ...providers.map((p) => ({ ...p, ready: isProviderReady(p), checking: isProviderChecking(p) })),
    ...extra.map((p) => ({ ...p, displayName: p.name, ready: p.readyForAsk, checking: false })),
  ]
  const install = async (kind: ProviderKind, label: string) => {
    if (!window.confirm(t('onboarding.discovered.installConfirm', { label }))) {
      return
    }
    setBusy(true)
    try {
      await api(`/api/providers/${kind}/install`, { method: 'POST' })
      setNotice(t('onboarding.discovered.installStarted'))
    } catch (error) {
      setNotice(apiErrorMessage(error, t('onboarding.discovered.installError')))
    } finally {
      setBusy(false)
    }
  }
  const rescan = async () => {
    setBusy(true)
    setNotice('')
    const results = await Promise.allSettled([...providers.map((p) => refreshProvider(p.kind)), checkAdditionalProviders()])
    reload()
    if (results.some((r) => r.status === 'rejected')) {
      setNotice(t('onboarding.discovered.rescanError'))
    }
    setBusy(false)
  }
  return (
    <section aria-label={t('onboarding.discovered.aria')} className="border-t border-border px-3.5 pb-2 text-ui">
      {rows.map((p) => (
        <div key={p.kind} className="flex min-h-11 flex-wrap items-center gap-2 border-b border-border/60 py-1.5">
          <AgentIcon provider={p.kind} name={p.displayName} className="size-4" />
          <span className="font-medium">{p.displayName}</span>
          <span className="mr-auto text-meta text-muted-foreground">{p.version}</span>
          {p.ready ? <span className="flex items-center gap-1 text-success"><CheckCircle2 className="size-4" />{t('common.ready')}</span>
            : p.checking ? <span className="flex gap-1"><CircleDashed className="size-4" />{t('common.checking')}</span>
              : p.installed ? <ProviderSignIn kind={p.kind} label={p.displayName} onSignedIn={reload} />
                : <button type="button" disabled={busy} onClick={() => void install(p.kind, p.displayName)} className="flex items-center gap-1 text-brand-text">
                  <Download className="size-4" />{t('common.install')}
                </button>}
        </div>
      ))}
      <div className="flex items-center justify-between gap-2 pt-2 text-meta text-muted-foreground">
        <span role="status">{notice || t('onboarding.discovered.hint')}</span>
        <button type="button" className="inline-flex shrink-0 items-center gap-1 text-brand-text" disabled={busy} onClick={() => void rescan()}>
          <RefreshCw className="size-3.5" />{t('common.rescan')}
        </button>
      </div>
    </section>
  )
}
