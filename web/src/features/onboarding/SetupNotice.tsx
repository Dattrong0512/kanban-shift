import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bot, Plug, X } from 'lucide-react'
import { Button } from '../../components'
import { getJiraConnection, type JiraConnection } from '../../lib/jira'
import {
  isProviderChecking,
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  type AdditionalCliReadiness,
  type ProviderStatus,
} from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

export const SETUP_NOTICE_DISMISSED_KEY = 'kanbanshift.setupNoticeDismissed'

const SETUP_EVENTS = ['ProviderChanged', 'JiraConnectionChanged'] as const

export interface SetupNoticeProps {
  realtime?: Realtime | null
  onOpenProviders: () => void
  onOpenJira: () => void
  /** Optional overrides for isolated tests. */
  loadProviders?: () => Promise<ProviderStatus[]>
  loadAdditionalProviders?: () => Promise<AdditionalCliReadiness[]>
  loadJira?: () => Promise<JiraConnection>
}

interface SetupSnapshot {
  providerReady: boolean | null
  jiraStatus: JiraConnection['status'] | null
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

function describeMissing(needsProvider: boolean, needsJira: boolean, jiraStatus: JiraConnection['status'] | null): string {
  const jiraIssue = jiraStatus === 'reconnectRequired' ? 'Jira needs to be reconnected' : 'Jira is not connected'

  if (needsProvider && needsJira) {
    return `No agent CLI is ready, and ${jiraIssue}.`
  }

  if (needsProvider) {
    return 'No agent CLI is ready yet.'
  }

  return `${jiraIssue}.`
}

/**
 * Non-blocking Warm Paper notice bar shown at the top of the workspace while no agent CLI is ready
 * or Jira is disconnected. Updates live via realtime events and dismisses per browser session.
 */
export function SetupNotice({
  realtime = null,
  onOpenProviders,
  onOpenJira,
  loadProviders = listProviders,
  loadAdditionalProviders = listAdditionalProviders,
  loadJira = getJiraConnection,
}: SetupNoticeProps) {
  const [dismissed, setDismissed] = useState<boolean>(readDismissed)
  const [snapshot, setSnapshot] = useState<SetupSnapshot>({
    providerReady: null,
    jiraStatus: null,
  })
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
      safeCall(loadJira),
    ]).then(([providersResult, additionalResult, jiraResult]) => {
      if (!mounted.current || request !== latest.current) {
        return
      }

      setSnapshot((prev) => {
        let providerReady = prev.providerReady

        const additionalReady =
          additionalResult.status === 'fulfilled' &&
          Array.isArray(additionalResult.value) &&
          additionalResult.value.some((entry) => entry?.readyForAsk === true)

        if (providersResult.status === 'fulfilled' && Array.isArray(providersResult.value)) {
          const primaryProviders = providersResult.value.filter(isPrimaryProviderRecord)
          const primaryReady = primaryProviders.some(isProviderReady)
          const anyChecking = primaryProviders.some(isProviderChecking)

          if (primaryReady || additionalReady) {
            providerReady = true
          } else if (anyChecking) {
            providerReady = null
          } else {
            providerReady = false
          }
        } else if (additionalReady) {
          providerReady = true
        }

        let jiraStatus = prev.jiraStatus

        if (
          jiraResult.status === 'fulfilled' &&
          jiraResult.value !== null &&
          typeof jiraResult.value === 'object' &&
          typeof jiraResult.value.status === 'string'
        ) {
          jiraStatus = jiraResult.value.status
        }

        if (providerReady === prev.providerReady && jiraStatus === prev.jiraStatus) {
          return prev
        }

        return { providerReady, jiraStatus }
      })
    })
  }, [dismissed, loadProviders, loadAdditionalProviders, loadJira])

  useEffect(() => {
    reload()
  }, [reload])

  useRealtimeEvents(realtime, SETUP_EVENTS, null, reload)

  const dismiss = () => {
    writeDismissed()
    setDismissed(true)
  }

  const needsProvider = snapshot.providerReady === false
  const needsJira = snapshot.jiraStatus !== null && snapshot.jiraStatus !== 'connected'

  if (dismissed || (!needsProvider && !needsJira)) {
    return null
  }

  const summary = describeMissing(needsProvider, needsJira, snapshot.jiraStatus)

  return (
    <div
      role="region"
      aria-label="Setup notice"
      className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-2 border-b border-border bg-surface px-4 py-2"
    >
      <div className="flex min-w-0 flex-1 items-center gap-2 text-[13px]">
        <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
        <p className="min-w-0 text-foreground">
          <span className="font-semibold">Finish setup:</span>{' '}
          <span className="text-muted-foreground">{summary}</span>
        </p>
      </div>
      <div className="flex flex-wrap items-center gap-2">
        {needsProvider && (
          <Button variant="secondary" onClick={onOpenProviders}>
            <Bot aria-hidden="true" className="size-4 shrink-0" />
            Provider settings
          </Button>
        )}
        {needsJira && (
          <Button variant="secondary" onClick={onOpenJira}>
            <Plug aria-hidden="true" className="size-4 shrink-0" />
            Connect Jira
          </Button>
        )}
        <Button variant="icon" aria-label="Dismiss setup notice" title="Dismiss setup notice" onClick={dismiss}>
          <X aria-hidden="true" className="size-4" />
        </Button>
      </div>
    </div>
  )
}
