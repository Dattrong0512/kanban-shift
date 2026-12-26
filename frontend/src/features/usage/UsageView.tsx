import { useCallback, useEffect, useMemo, useState } from 'react'
import { Activity, AlertTriangle, Download, RefreshCw } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { OptionPicker } from '../../shared/ui/OptionPicker'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { listProjects } from '../projects/projectApi'
import type { ProviderKind } from '../providers/providerApi'
import {
  formatPeriodRange,
  getUsage,
  refreshProviderQuota,
  usageCsvUrl,
  type UsagePeriod,
  type UsageResponse,
} from './usageApi'
import {
  deriveByModel,
  deriveByProject,
  deriveHeatmap,
  deriveModelHealth,
  deriveOverview,
  deriveQuotaSnapshots,
  deriveRecentErrors,
  deriveRecentRequests,
} from './usageDerive'
import { UsageOverviewTab } from './UsageOverviewTab'
import { UsageQuotaTab } from './UsageQuotaTab'
import { UsageTurnsTable } from './UsageTurnsTable'

export interface UsageViewProps {
  realtime?: Realtime | null
  onOpenTicket?: (ticketId: string) => void
  initialDays?: number
}

type UsageTabId = 'overview' | 'requests' | 'errors' | 'quota'

const TABS: ReadonlyArray<{ id: UsageTabId; label: string }> = [
  { id: 'overview', label: 'Overview' },
  { id: 'requests', label: 'Requests' },
  { id: 'errors', label: 'Errors' },
  { id: 'quota', label: 'Quota' },
]

const PERIOD_OPTIONS: ReadonlyArray<{ id: UsagePeriod; label: string; days: number }> = [
  { id: '24h', label: 'Last 24 hours', days: 1 },
  { id: 'weekly', label: 'Current weekly quota', days: 7 },
  { id: '7d', label: 'Last 7 days', days: 7 },
  { id: '14d', label: 'Last 14 days', days: 14 },
  { id: '30d', label: 'Last 30 days', days: 30 },
]

const PROVIDER_OPTIONS: ReadonlyArray<{ id: ProviderKind | 'all'; label: string }> = [
  { id: 'all', label: 'All providers' },
  { id: 'claudeCode', label: 'Claude Code' },
  { id: 'codex', label: 'Codex' },
  { id: 'geminiCli', label: 'Gemini CLI' },
]

const FILTER_CLASS =
  'h-9 cursor-pointer rounded-control border bg-card px-3.5 text-ui font-medium text-foreground shadow-card hover:bg-muted'

const REFRESH_EVENTS = ['SessionChanged', 'ProviderChanged', 'TerminalChanged'] as const

function initialPeriodFromDays(initialDays: number | undefined): UsagePeriod {
  if (initialDays === 1) {
    return '24h'
  }

  if (initialDays === 7) {
    return '7d'
  }

  if (initialDays === 14) {
    return '14d'
  }

  if (initialDays === 30) {
    return '30d'
  }

  return 'weekly'
}

function daysForPeriod(period: UsagePeriod): number {
  const matched = PERIOD_OPTIONS.find((item) => item.id === period)
  return matched ? matched.days : 7
}

export function UsageView({ realtime = null, onOpenTicket, initialDays }: UsageViewProps) {
  const [activeTab, setActiveTab] = useState<UsageTabId>('overview')
  const [period, setPeriod] = useState<UsagePeriod>(() => initialPeriodFromDays(initialDays))
  const [provider, setProvider] = useState<ProviderKind | 'all'>('all')
  const [projectId, setProjectId] = useState<string>('all')
  const [projects, setProjects] = useState<Project[]>([])
  const [reloadNonce, setReloadNonce] = useState<number>(0)
  const [refreshingQuota, setRefreshingQuota] = useState<boolean>(false)
  const [result, setResult] = useState<{ key: string | null; data: UsageResponse | null; error: string | null }>({
    key: null,
    data: null,
    error: null,
  })

  const days = daysForPeriod(period)
  // Send local - UTC offset minutes (e.g. +420 for UTC+7) to match backend UsageService TimeSpan.FromMinutes(tzMinutes).
  const tzOffsetMinutes = useMemo(() => {
    const rawOffset = -new Date().getTimezoneOffset()
    return rawOffset === 0 ? 0 : rawOffset
  }, [])
  const filterKey = `${period}:${days}:${provider}:${projectId}:`
  const requestKey = `${filterKey}${reloadNonce}`
  const loading = result.key !== requestKey
  const data = result.data
  // A live refresh keeps the open page. New filters start at the first page again.
  const showsFilter = result.key?.startsWith(filterKey) === true
  const error = result.error

  const refresh = useCallback(() => {
    setReloadNonce((n) => n + 1)
  }, [])

  useRealtimeEvents(realtime, REFRESH_EVENTS, null, refresh)

  useEffect(() => {
    let active = true

    listProjects()
      .then((list) => {
        if (!active || !Array.isArray(list)) {
          return
        }

        setProjects(list)
      })
      .catch(() => undefined)

    return () => {
      active = false
    }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    let active = true

    getUsage({
      days,
      period,
      projectId: projectId === 'all' ? undefined : projectId,
      provider: provider === 'all' ? undefined : provider,
      tzOffsetMinutes,
      signal: controller.signal,
    })
      .then((res) => {
        if (!active) {
          return
        }

        setResult({ key: requestKey, data: res, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setResult((prev) => ({
          key: requestKey,
          data: prev.data,
          error: apiErrorMessage(err, 'Could not load usage metrics.'),
        }))
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [days, period, projectId, provider, tzOffsetMinutes, requestKey])

  const triggerQuotaRefresh = useCallback(async () => {
    const providersToRefresh: ProviderKind[] =
      data && data.quotas.length > 0
        ? data.quotas.map((entry) => entry.provider)
        : ['claudeCode', 'codex', 'geminiCli']

    setRefreshingQuota(true)

    try {
      await Promise.allSettled(providersToRefresh.map((kind) => refreshProviderQuota(kind)))
    } finally {
      setRefreshingQuota(false)
      refresh()
    }
  }, [data, refresh])

  const handleHeaderRefresh = useCallback(() => {
    if (activeTab === 'quota') {
      void triggerQuotaRefresh()
      return
    }

    refresh()
  }, [activeTab, triggerQuotaRefresh, refresh])

  const overview = useMemo(() => (data ? deriveOverview(data) : null), [data])
  const heatmap = useMemo(() => (data ? deriveHeatmap(data) : []), [data])
  const modelHealth = useMemo(() => (data ? deriveModelHealth(data) : []), [data])
  const byModel = useMemo(() => (data ? deriveByModel(data) : []), [data])
  const byProject = useMemo(() => (data ? deriveByProject(data) : []), [data])
  const recentRequests = useMemo(() => (data ? deriveRecentRequests(data) : []), [data])
  const recentErrors = useMemo(() => (data ? deriveRecentErrors(data) : []), [data])
  const quotaSnapshots = useMemo(() => (data ? deriveQuotaSnapshots(data) : []), [data])

  const projectOptions = useMemo(() => {
    const map = new Map<string, string>()

    for (const proj of projects) {
      if (proj.id && proj.name) {
        map.set(proj.id, proj.name)
      }
    }

    for (const proj of byProject) {
      if (proj.projectId && !map.has(proj.projectId)) {
        map.set(proj.projectId, proj.projectName)
      }
    }

    return [...map.entries()].map(([id, name]) => ({ id, name }))
  }, [projects, byProject])

  const ticketKeysById = useMemo(() => {
    const map = new Map<string, string>()

    if (data) {
      for (const row of data.byTicket) {
        if (row.ticketId && row.ticketKey) {
          map.set(row.ticketId, row.ticketKey)
        }
      }
    }

    return map
  }, [data])

  const periodRangeText = useMemo(() => {
    if (!overview || !data) {
      return null
    }

    return formatPeriodRange(
      overview.periodStartMs,
      overview.periodEndMs,
      overview.periodResetsAtMs,
      data.generatedAt,
    )
  }, [overview, data])

  const errorBadgeCount = overview ? overview.errorCount : recentErrors.length

  return (
    <div className="h-full overflow-y-auto bg-background">
      <div className="mx-auto flex max-w-[1200px] flex-col gap-4 p-6">
        {/* Top header bar with title, 4 segmented sub-tabs, and refresh button */}
        <header className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex items-center gap-2.5">
            <span
              aria-hidden="true"
              className="inline-flex size-8 items-center justify-center rounded-[10px] border border-border bg-surface text-primary"
            >
              <Activity className="size-4" />
            </span>
            <h1 className="m-0 font-serif text-heading font-medium leading-tight text-foreground">Usage</h1>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <div
              role="tablist"
              aria-label="Usage sections"
              className="inline-flex items-center gap-0.5 rounded-pill border border-border bg-surface p-1"
            >
              {TABS.map((tab) => {
                const selected = activeTab === tab.id

                return (
                  <button
                    key={tab.id}
                    type="button"
                    role="tab"
                    id={`usage-tab-${tab.id}`}
                    aria-selected={selected}
                    aria-controls={`usage-panel-${tab.id}`}
                    onClick={() => setActiveTab(tab.id)}
                    className={`inline-flex cursor-pointer items-center gap-1.5 rounded-pill px-3.5 py-1 text-ui transition-colors duration-150 ease-out ${
                      selected
                        ? 'bg-card font-semibold text-foreground shadow-card'
                        : 'text-muted-foreground hover:text-foreground'
                    }`}
                  >
                    <span>{tab.label}</span>
                    {tab.id === 'errors' && errorBadgeCount > 0 && (
                      <span className="rounded-pill bg-danger/15 px-1.5 py-0 font-mono text-code font-semibold tabular-nums text-danger">
                        {errorBadgeCount}
                      </span>
                    )}
                  </button>
                )
              })}
            </div>

            <Button
              variant="icon"
              aria-label={activeTab === 'quota' ? 'Refresh usage and quota' : 'Refresh usage'}
              title={activeTab === 'quota' ? 'Refresh usage and quota' : 'Refresh usage'}
              onClick={handleHeaderRefresh}
              disabled={loading || refreshingQuota}
            >
              <RefreshCw
                aria-hidden="true"
                className={`size-4 ${loading || refreshingQuota ? 'animate-spin' : ''}`}
              />
            </Button>
          </div>
        </header>

        {/* Filter bar */}
        {activeTab !== 'quota' && (
          <div
            role="region"
            aria-label="Usage filters"
            className="flex flex-wrap items-center gap-2.5"
          >
            <OptionPicker
              id="usage-period"
              name="Usage period"
              floating
              className={FILTER_CLASS}
              options={PERIOD_OPTIONS}
              value={period}
              onChoose={(next) => setPeriod(next as UsagePeriod)}
            />
            <OptionPicker
              id="usage-provider"
              name="Provider"
              floating
              className={FILTER_CLASS}
              options={PROVIDER_OPTIONS}
              value={provider}
              onChoose={(next) => setProvider(next as ProviderKind | 'all')}
            />
            <OptionPicker
              id="usage-project"
              name="Project"
              floating
              className={FILTER_CLASS}
              options={[{ id: 'all', label: 'All projects' }, ...projectOptions.map((proj) => ({ id: proj.id, label: proj.name }))]}
              value={projectId}
              onChoose={setProjectId}
            />

            <a
              href={usageCsvUrl({
                days,
                period,
                projectId: projectId === 'all' ? undefined : projectId,
                provider: provider === 'all' ? undefined : provider,
                tzOffsetMinutes,
              })}
              download
              title="Every request of this period and these filters"
              className={`${FILTER_CLASS} inline-flex items-center gap-2`}
            >
              <Download aria-hidden="true" className="size-4" />
              Export CSV
            </a>

            {periodRangeText && (
              <span className="ml-auto font-mono text-code tabular-nums text-muted-foreground">
                {periodRangeText}
              </span>
            )}
          </div>
        )}

        {error && (
          <div
            role="alert"
            className="flex items-center gap-2 rounded-card border border-danger/40 bg-card px-4 py-3 text-ui text-danger"
          >
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
            <Button variant="secondary" onClick={refresh} className="ml-auto h-8 px-3 text-ui">
              Retry
            </Button>
          </div>
        )}

        {!data && loading && (
          <div role="status" className="rounded-card border border-border bg-card p-6 text-ui text-muted-foreground">
            Loading usage metrics…
          </div>
        )}

        {data && overview && (
          <>
            {activeTab === 'overview' && (
              <div role="tabpanel" id="usage-panel-overview" aria-labelledby="usage-tab-overview">
                <UsageOverviewTab
                  days={data.days}
                  overview={overview}
                  heatmap={heatmap}
                  modelHealth={modelHealth}
                  byModel={byModel}
                  byProject={byProject}
                  byTicket={data.byTicket}
                  breakdown={data.breakdown}
                  quotas={data.quotas}
                  failures={data.failures ?? []}
                  onShowErrors={() => setActiveTab('errors')}
                  onShowQuota={() => setActiveTab('quota')}
                  onOpenTicket={onOpenTicket}
                  onSelectProject={(id) => setProjectId(id)}
                />
              </div>
            )}

            {activeTab === 'requests' && (
              <div role="tabpanel" id="usage-panel-requests" aria-labelledby="usage-tab-requests">
                <UsageTurnsTable
                  key={filterKey}
                  mode="requests"
                  paging={showsFilter && data.overview ? { start: data.overview.periodStartMs, end: data.overview.periodEndMs,
                    total: data.overview.requestCount, provider, projectId } : undefined}
                  rows={recentRequests}
                  ticketKeysById={ticketKeysById}
                  onOpenTicket={onOpenTicket}
                />
              </div>
            )}

            {activeTab === 'errors' && (
              <div role="tabpanel" id="usage-panel-errors" aria-labelledby="usage-tab-errors">
                <UsageTurnsTable
                  key={filterKey}
                  mode="errors"
                  paging={showsFilter && data.overview ? { start: data.overview.periodStartMs, end: data.overview.periodEndMs,
                    total: data.overview.errorCount, provider, projectId } : undefined}
                  rows={recentErrors}
                  ticketKeysById={ticketKeysById}
                  onOpenTicket={onOpenTicket}
                />
              </div>
            )}

            {activeTab === 'quota' && (
              <div role="tabpanel" id="usage-panel-quota" aria-labelledby="usage-tab-quota">
                <UsageQuotaTab
                  generatedAt={data.generatedAt}
                  quotas={data.quotas}
                  quotaSnapshots={quotaSnapshots}
                  byModel={byModel}
                  refreshingQuota={refreshingQuota}
                  onRefreshQuota={() => {
                    void triggerQuotaRefresh()
                  }}
                />
              </div>
            )}
          </>
        )}
      </div>
    </div>
  )
}
