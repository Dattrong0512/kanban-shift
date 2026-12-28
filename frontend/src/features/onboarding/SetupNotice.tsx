import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bot, Plug, X } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { useT, type TranslateFn } from '../../lib/useLanguage'
import type { JiraConnection } from '../jira/jiraApi'
import {
  isProviderChecking,
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  type AdditionalCliReadiness,
  type ProviderStatus,
} from '../providers/providerApi'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

export const SETUP_NOTICE_DISMISSED_KEY = 'kanbanshift.setupNoticeDismissed'

const SETUP_EVENTS = ['ProviderChanged'] as const

export interface SetupNoticeProps {
  realtime?: Realtime | null
  onOpenProviders: () => void
  onOpenJira: () => void
  jiraStatus: JiraConnection['status'] | null | undefined
  /** Optional overrides for isolated tests. */
  loadProviders?: () => Promise<ProviderStatus[]>
  loadAdditionalProviders?: () => Promise<AdditionalCliReadiness[]>
}

function readDismissed(): boolean {
  try {
    return sessionStorage.getItem(SETUP_NOTICE_DISMISSED_KEY) === '1'
  } catch {
    return false
  }
}

function writeDismissed(): void {
  try {
    sessionStorage.setItem(SETUP_NOTICE_DISMISSED_KEY, '1')
  } catch {
    // Storage unavailable (private browsing or restricted context).
  }
}

function safeCall<T>(fn: () => Promise<T>): Promise<T> {
  try {
    return Promise.resolve(fn())
  } catch (err) {
    return Promise.reject(err)
  }
}

function isPrimaryProviderRecord(value: unknown): value is ProviderStatus {
  return value !== null && typeof value === 'object' && 'auth' in value && 'profiles' in value && 'installed' in value
}

function describeMissing(
  needsProvider: boolean,
  needsJira: boolean,
  jiraStatus: JiraConnection['status'] | null,
  t: TranslateFn,
): string {
  const jiraIssue = jiraStatus === 'reconnectRequired' ? t('setupNotice.jiraReconnect') : t('setupNotice.jiraDisconnected')

  if (needsProvider && needsJira) {
    return t('setupNotice.missingBoth', { jiraIssue })
  }

  if (needsProvider) {
    return t('setupNotice.missingProvider')
  }

  return t('setupNotice.missingJiraOnly', { jiraIssue })
}

/**
 * Non-blocking Warm Paper notice bar shown at the top of the workspace while no agent CLI is ready
 * or Jira is disconnected. Updates live via realtime events and dismisses per browser session.
 */
export function SetupNotice({
  realtime = null,
  onOpenProviders,
  onOpenJira,
  jiraStatus,
  loadProviders = listProviders,
  loadAdditionalProviders = listAdditionalProviders,
}: SetupNoticeProps) {
  const t = useT()
  const [dismissed, setDismissed] = useState<boolean>(readDismissed)
  const [providerReady, setProviderReady] = useState<boolean | null | undefined>()
  const mounted = useRef(true)
  const latest = useRef(0)

  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])

  const reload = useCallback(() => {
    if (dismissed) {
      return
    }

    const request = ++latest.current

    void Promise.allSettled([
      safeCall(loadProviders),
      safeCall(loadAdditionalProviders),
    ]).then(([providersResult, additionalResult]) => {
      if (!mounted.current || request !== latest.current) {
        return
      }

      const additionalReady =
        additionalResult.status === 'fulfilled' &&
        Array.isArray(additionalResult.value) &&
        additionalResult.value.some((entry) => entry?.readyForAsk === true)

      if (providersResult.status === 'fulfilled' && Array.isArray(providersResult.value)) {
        const primaryProviders = providersResult.value.filter(isPrimaryProviderRecord)
        const primaryReady = primaryProviders.some(isProviderReady)
        const anyChecking = primaryProviders.some(isProviderChecking)

        setProviderReady(primaryReady || additionalReady ? true : anyChecking ? null : false)
      } else {
        setProviderReady((previous) => additionalReady ? true : (previous ?? null))
      }
    })
  }, [dismissed, loadProviders, loadAdditionalProviders])

  useEffect(() => {
    reload()
  }, [reload])

  useRealtimeEvents(realtime, SETUP_EVENTS, null, reload)

  const dismiss = () => {
    writeDismissed()
    setDismissed(true)
  }

  if (providerReady === undefined || jiraStatus === undefined) {
    return null
  }

  const needsProvider = providerReady === false
  const needsJira = jiraStatus !== null && jiraStatus !== 'connected'

  if (dismissed || (!needsProvider && !needsJira)) {
    return null
  }

  const summary = describeMissing(needsProvider, needsJira, jiraStatus, t)

  return (
    <div
      role="region"
      aria-label={t('setupNotice.regionAria')}
      className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-2 border-b border-border bg-surface px-4 py-2"
    >
      <div className="flex min-w-0 flex-1 items-center gap-2 text-ui">
        <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
        <p className="min-w-0 text-foreground">
          <span className="font-semibold">{t('setupNotice.prefix')}</span>{' '}
          <span className="text-muted-foreground">{summary}</span>
        </p>
      </div>
      <div className="flex flex-wrap items-center gap-2">
        {needsProvider && (
          <Button variant="secondary" onClick={onOpenProviders}>
            <Bot aria-hidden="true" className="size-4 shrink-0" />
            {t('setupNotice.providerSettings')}
          </Button>
        )}
        {needsJira && (
          <Button variant="secondary" onClick={onOpenJira}>
            <Plug aria-hidden="true" className="size-4 shrink-0" />
            {t('setupNotice.connectJira')}
          </Button>
        )}
        <Button variant="icon" aria-label={t('setupNotice.dismiss')} title={t('setupNotice.dismiss')} onClick={dismiss}>
          <X aria-hidden="true" className="size-4" />
        </Button>
      </div>
    </div>
  )
}
