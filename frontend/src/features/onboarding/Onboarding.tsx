import { DiscoveredAgents } from './DiscoveredAgents'
import { setChatFirst } from '../workspace/workspaceLayoutStore'
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type FormEvent } from 'react'
import {
  AlertTriangle,
  ArrowLeft,
  Check,
  CheckCircle2,
  CircleAlert,
  CircleMinus,
  Copy,
  FolderGit2,
  FolderOpen,
  Link2,
  Loader2,
  Plus,
  Rocket,
  Settings,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button, Card, Chip, Disclosure, FIELD_INPUT_CLASS, InlineCodeText, type ChipTone } from '../../shared/ui'
import { apiErrorMessage } from '../../lib/api'
import { useT, type TranslateFn } from '../../lib/useLanguage'
import { getJiraConnection, type JiraConnection } from '../jira/jiraApi'
import { addProject, dismissSuggestion, getOnboarding, pickFolder } from '../projects/projectApi'
import {
  isProviderChecking,
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  type AdditionalCliReadiness,
  type ProviderStatus,
} from '../providers/providerApi'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'
import type { CheckState, EnvironmentCheck, OnboardingState, Project } from '../../lib/types'
import { JiraConnectPanel } from '../jira/JiraConnectPanel'
import { ProvidersSettings } from '../providers/ProvidersSettings'

const AGENT_CLI_IDS = new Set(['claude', 'codex', 'gemini'])
const PROVIDER_EVENTS = ['ProviderChanged'] as const
const JIRA_EVENTS = ['JiraConnectionChanged'] as const

const STATE: Record<CheckState, { icon: LucideIcon; tone: string }> = {
  ok: { icon: CheckCircle2, tone: 'text-success' },
  warning: { icon: AlertTriangle, tone: 'text-warning' },
  missing: { icon: CircleAlert, tone: 'text-warning' },
  error: { icon: XCircle, tone: 'text-danger' },
}

export interface OnboardingProps {
  projects: Project[]
  onProjectAdded: (p: Project) => void
  onLaunch: () => void
  realtime?: Realtime | null
  fromWorkspace?: boolean
  onCancel?: () => void
  /** Injected in tests. */
  load?: () => Promise<OnboardingState>
  loadProviders?: () => Promise<ProviderStatus[]>
  loadAdditionalProviders?: () => Promise<AdditionalCliReadiness[]>
  loadJira?: () => Promise<JiraConnection>
}

interface ChipSummary {
  icon: LucideIcon
  tone: ChipTone
  text: string
  spin?: boolean
}

function getReadyProviderNames(
  providers: ProviderStatus[] | null,
  additionalProviders: AdditionalCliReadiness[] | null,
): string[] {
  const names: string[] = []

  if (providers) {
    for (const provider of providers) {
      if (isProviderReady(provider) && !names.includes(provider.displayName)) {
        names.push(provider.displayName)
      }
    }
  }

  if (additionalProviders) {
    for (const additional of additionalProviders) {
      if (additional.readyForAsk === true && !names.includes(additional.name)) {
        names.push(additional.name)
      }
    }
  }

  return names
}

function summarizeProviders(
  providers: ProviderStatus[] | null,
  additionalProviders: AdditionalCliReadiness[] | null,
  allLoaded: boolean,
  t: TranslateFn,
): ChipSummary {
  const readyNames = getReadyProviderNames(providers, additionalProviders)

  if (readyNames.length > 0) {
    return {
      icon: CheckCircle2,
      tone: 'success',
      text: t('onboarding.step2.providersReady', { names: readyNames.join(', ') }),
    }
  }

  const anyChecking = providers !== null && providers.some(isProviderChecking)

  if (!allLoaded || anyChecking) {
    return {
      icon: Loader2,
      tone: 'neutral',
      text: t('common.checkingEllipsis'),
      spin: true,
    }
  }

  return {
    icon: AlertTriangle,
    tone: 'warning',
    text: t('onboarding.step2.providersNotSetUp'),
  }
}

function getJiraSiteName(connection: JiraConnection): string {
  const matched = connection.cloudId ? connection.sites.find((s) => s.cloudId === connection.cloudId) : undefined

  if (matched?.name?.trim()) {
    return matched.name.trim()
  }

  if (connection.siteUrl?.trim()) {
    try {
      const hostname = new URL(connection.siteUrl).hostname

      if (hostname) {
        return hostname
      }
    } catch {
      try {
        const hostname = new URL(`https://${connection.siteUrl.trim()}`).hostname

        if (hostname) {
          return hostname
        }
      } catch {
        return connection.siteUrl.trim()
      }
    }
  }

  return 'Atlassian'
}

function summarizeJira(connection: JiraConnection | null, loaded: boolean, t: TranslateFn): ChipSummary {
  if (!loaded) {
    return {
      icon: Loader2,
      tone: 'neutral',
      text: t('common.checkingEllipsis'),
      spin: true,
    }
  }

  if (connection?.status === 'connected') {
    return {
      icon: CheckCircle2,
      tone: 'success',
      text: t('onboarding.step2.jiraConnected', { site: getJiraSiteName(connection) }),
    }
  }

  if (connection?.status === 'reconnectRequired' || connection?.status === 'error') {
    return {
      icon: AlertTriangle,
      tone: 'warning',
      text: t('onboarding.step2.jiraNotConnected'),
    }
  }

  return {
    icon: CircleAlert,
    tone: 'neutral',
    text: t('onboarding.step2.jiraNotConnected'),
  }
}

function summarizeEnvironment(state: OnboardingState | null, t: TranslateFn): string {
  if (!state) {
    return t('onboarding.step1.checkingEnvironment')
  }

  const agentChecks = state.checks.filter((c) => AGENT_CLI_IDS.has(c.id))
  const nonAgentChecks = state.checks.filter((c) => !AGENT_CLI_IDS.has(c.id))
  const anyAgentCliInstalled = agentChecks.some((c) => c.state === 'ok')
  const total = nonAgentChecks.length + (agentChecks.length > 0 ? 1 : 0)
  const okCount = nonAgentChecks.filter((c) => c.state === 'ok').length + (anyAgentCliInstalled ? 1 : 0)

  if (okCount === total) {
    return t('onboarding.step1.envPassed', { ok: okCount, total })
  }

  const issues = total - okCount
  return issues === 1
    ? t('onboarding.step1.envPassedOneNote', { ok: okCount, total, issues })
    : t('onboarding.step1.envPassedManyNotes', { ok: okCount, total, issues })
}

/**
 * Warm Paper two-step onboarding wizard (D3, D5, D13):
 * Step 1 adds a local Git repository and surfaces environment checks behind a Disclosure.
 * Step 2 optionally configures Agent CLIs and Jira inline via accordions before launching the workspace.
 */
export function Onboarding({
  projects,
  onProjectAdded,
  onLaunch,
  realtime = null,
  fromWorkspace = false,
  onCancel,
  load = getOnboarding,
  loadProviders = listProviders,
  loadAdditionalProviders = listAdditionalProviders,
  loadJira = getJiraConnection,
}: OnboardingProps) {
  const t = useT()
  const [step, setStep] = useState<'project' | 'tools'>('project')
  const [compact, setCompact] = useState(true)
  const [addedProject, setAddedProject] = useState<Project | null>(null)
  const [openPanel, setOpenPanel] = useState<'providers' | 'jira' | null>(null)
  const [state, setState] = useState<OnboardingState | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [providers, setProviders] = useState<ProviderStatus[] | null>(null)
  const [providersLoaded, setProvidersLoaded] = useState(false)
  const [additionalProviders, setAdditionalProviders] = useState<AdditionalCliReadiness[] | null>(null)
  const [additionalLoaded, setAdditionalLoaded] = useState(false)
  const [jira, setJira] = useState<JiraConnection | null>(null)
  const [jiraLoaded, setJiraLoaded] = useState(false)
  const [path, setPath] = useState('')
  const [busy, setBusy] = useState<'add' | 'browse' | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [copiedCheckId, setCopiedCheckId] = useState<string | null>(null)
  const [copyAnnouncement, setCopyAnnouncement] = useState('')

  const mountedRef = useRef(true)
  const step2HeadingRef = useRef<HTMLHeadingElement>(null)
  const copyTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const providersRef = useRef<ProviderStatus[] | null>(null)
  const additionalRef = useRef<AdditionalCliReadiness[] | null>(null)
  const jiraRef = useRef<JiraConnection | null>(null)
  const providersLoadRef = useRef<Promise<ProviderStatus[]> | null>(null)
  const additionalLoadRef = useRef<Promise<AdditionalCliReadiness[]> | null>(null)
  const jiraLoadRef = useRef<Promise<JiraConnection | null> | null>(null)

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false

      if (copyTimerRef.current !== null) {
        clearTimeout(copyTimerRef.current)
        copyTimerRef.current = null
      }
    }
  }, [])

  useEffect(() => {
    let cancelled = false

    load()
      .then((s) => {
        if (cancelled) {
          return
        }

        setState(s)

        if (s.pendingProject?.repoRoot && !s.pendingProject.alreadyAdded) {
          setPath(s.pendingProject.repoRoot)
        }
      })
      .catch(() => {
        if (!cancelled) {
          setLoadError(t('onboarding.step1.loadError'))
        }
      })

    return () => {
      cancelled = true
    }
  }, [load, t])

  const reloadProviders = useCallback(() => {
    const providersPromise = loadProviders()
      .then((list) => {
        const normalized = Array.isArray(list) ? list : []

        if (mountedRef.current) {
          providersRef.current = normalized
          setProviders(normalized)
          setProvidersLoaded(true)
        }

        return normalized
      })
      .catch(() => {
        if (mountedRef.current) {
          setProvidersLoaded(true)
        }

        return providersRef.current ?? []
      })

    const additionalPromise = loadAdditionalProviders()
      .then((list) => {
        const normalized = Array.isArray(list) ? list : []

        if (mountedRef.current) {
          additionalRef.current = normalized
          setAdditionalProviders(normalized)
          setAdditionalLoaded(true)
        }

        return normalized
      })
      .catch(() => {
        if (mountedRef.current) {
          setAdditionalLoaded(true)
        }

        return additionalRef.current ?? []
      })

    providersLoadRef.current = providersPromise
    additionalLoadRef.current = additionalPromise
  }, [loadProviders, loadAdditionalProviders])

  const reloadJira = useCallback(() => {
    const jiraPromise = loadJira()
      .then((connection) => {
        if (mountedRef.current) {
          jiraRef.current = connection
          setJira(connection)
          setJiraLoaded(true)
        }

        return connection
      })
      .catch(() => {
        if (mountedRef.current) {
          setJiraLoaded(true)
        }

        return jiraRef.current
      })

    jiraLoadRef.current = jiraPromise
  }, [loadJira])

  useEffect(() => {
    reloadProviders()
  }, [reloadProviders])

  useEffect(() => {
    reloadJira()
  }, [reloadJira])

  useRealtimeEvents(realtime, PROVIDER_EVENTS, null, reloadProviders)
  useRealtimeEvents(realtime, JIRA_EVENTS, null, reloadJira)

  const refreshToolsOnReturn = useCallback(() => {
    reloadProviders()
    reloadJira()
  }, [reloadProviders, reloadJira])

  useTabReturnRefresh(refreshToolsOnReturn, step === 'tools')

  useLayoutEffect(() => {
    if (step === 'tools') {
      step2HeadingRef.current?.focus()
    }
  }, [step])

  const handleProvidersChange = useCallback((next: ProviderStatus[]) => {
    providersRef.current = next
    setProviders(next)
    setProvidersLoaded(true)
  }, [])

  const handleJiraChange = useCallback((next: JiraConnection | null) => {
    jiraRef.current = next
    setJira(next)
    setJiraLoaded(true)
  }, [])

  const resolveToolsReady = async (): Promise<boolean> => {
    const [latestProviders, latestAdditional, latestJira] = await Promise.all([
      providersRef.current !== null ? Promise.resolve(providersRef.current) : (providersLoadRef.current ?? Promise.resolve([])),
      additionalRef.current !== null ? Promise.resolve(additionalRef.current) : (additionalLoadRef.current ?? Promise.resolve([])),
      jiraRef.current !== null ? Promise.resolve(jiraRef.current) : (jiraLoadRef.current ?? Promise.resolve(null)),
    ])

    const readyNames = getReadyProviderNames(latestProviders, latestAdditional)
    return readyNames.length > 0 && latestJira?.status === 'connected'
  }

  const submit = async (value: string) => {
    const trimmed = value.trim()

    if (!trimmed) {
      return
    }

    setBusy('add')
    setError(null)
    setPath(trimmed)

    try {
      const project = await addProject(trimmed)

      if (!mountedRef.current) {
        return
      }

      onProjectAdded(project)
      setAddedProject(project)
      setPath('')
      setState((s) => (s ? { ...s, pendingProject: null } : s))

      if (fromWorkspace && (await resolveToolsReady())) {
        if (mountedRef.current) {
          onLaunch()
        }

        return
      }

      if (mountedRef.current) {
        setOpenPanel(null)
        setStep('tools')
      }
    } catch (e) {
      if (mountedRef.current) {
        setError(apiErrorMessage(e, t('onboarding.step1.addError')))
      }
    } finally {
      if (mountedRef.current) {
        setBusy(null)
      }
    }
  }

  const browse = async () => {
    setBusy('browse')
    setError(null)

    let picked: string | null

    try {
      const result = await pickFolder()
      picked = result.path
    } catch {
      if (mountedRef.current) {
        setError(t('onboarding.step1.browseError'))
        setBusy(null)
      }

      return
    }

    if (!mountedRef.current) {
      return
    }

    if (!picked) {
      setBusy(null)
      return
    }

    setPath(picked)
    await submit(picked)
  }

  const handleCopyFix = async (check: EnvironmentCheck) => {
    if (!check.fix) {
      return
    }

    try {
      await navigator.clipboard.writeText(check.fix)

      if (!mountedRef.current) {
        return
      }

      setCopiedCheckId(check.id)
      setCopyAnnouncement(t('onboarding.step1.copiedCommandAria', { label: check.label }))

      if (copyTimerRef.current !== null) {
        clearTimeout(copyTimerRef.current)
      }

      copyTimerRef.current = setTimeout(() => {
        if (mountedRef.current) {
          setCopiedCheckId(null)
          setCopyAnnouncement('')
        }

        copyTimerRef.current = null
      }, 2000)
    } catch {
      if (mountedRef.current) {
        setCopyAnnouncement(t('onboarding.step1.copyFailed'))
      }
    }
  }

  const pending = state?.pendingProject
  const showSuggestion = Boolean(pending && pending.repoRoot && !pending.alreadyAdded)
  const envSummary = summarizeEnvironment(state, t)
  const agentChecks = state?.checks.filter((c) => AGENT_CLI_IDS.has(c.id)) ?? []
  const anyAgentCliInstalled = agentChecks.some((c) => c.state === 'ok')
  const noAgentCliInstalled = agentChecks.length > 0 && !anyAgentCliInstalled
  const activeProject = addedProject ?? projects[0] ?? null
  const providerChip = summarizeProviders(providers, additionalProviders, providersLoaded && additionalLoaded, t)
  const jiraChip = summarizeJira(jira, jiraLoaded, t)

  if (step === 'tools') {
    return (
      <main className="flex h-full items-start justify-center overflow-y-auto p-6">
        <Card as="section" aria-labelledby="onboarding-title" padding="none" className="w-full max-w-[640px] bg-surface p-6 sm:my-auto sm:p-8">
          <div className="flex flex-col gap-6">
            <header className="flex items-start gap-3.5">
              <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="mt-0.5 size-10 shrink-0" />
              <div className="flex min-w-0 flex-1 flex-col gap-1">
                <p className="text-ui font-medium text-muted-foreground">{t('onboarding.step2.eyebrow')}</p>
                <h1
                  ref={step2HeadingRef}
                  id="onboarding-title"
                  tabIndex={-1}
                  className="font-serif text-heading font-medium leading-tight text-foreground"
                >
                  {t('onboarding.step2.title')}
                </h1>
                <p className="text-ui text-muted-foreground">{t('onboarding.step2.description')}</p>
              </div>
            </header>

            {activeProject && (
              <div className="flex flex-col gap-2 rounded-card border border-border bg-card px-3.5 py-3">
                <div className="flex flex-wrap items-center gap-2 text-ui">
                  <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                  <span className="font-semibold text-foreground">{activeProject.name}</span>
                  <code className="min-w-0 flex-1 truncate font-mono text-code text-muted-foreground" title={activeProject.repoPath}>
                    {activeProject.repoPath}
                  </code>
                  <Button
                    variant="ghost"
                    className="ml-auto h-8 px-3 text-ui"
                    onClick={() => {
                      setOpenPanel(null)
                      setError(null)
                      setStep('project')
                    }}
                  >
                    {t('common.change')}
                  </Button>
                </div>
                {activeProject.inSyncedFolder && (
                  <p className="flex items-center gap-1.5 text-meta text-warning">
                    <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>{t('onboarding.step2.syncedWarning')}</span>
                  </p>
                )}
              </div>
            )}

            <div className="flex flex-col gap-3">
              <div className="overflow-hidden rounded-card border border-border bg-card">
                <div className="flex flex-wrap items-center justify-between gap-3 px-3.5 py-3">
                  <div className="flex min-w-0 flex-wrap items-center gap-2">
                    <span className="text-ui font-semibold text-foreground">{t('onboarding.step2.agentCli')}</span>
                    <Chip tone={providerChip.tone} icon={providerChip.icon} spin={providerChip.spin}>
                      {providerChip.text}
                    </Chip>
                  </div>
                  <Button
                    id="onboarding-providers-trigger"
                    variant="secondary"
                    aria-expanded={openPanel === 'providers'}
                    aria-controls="onboarding-providers-panel"
                    onClick={() => setOpenPanel((current) => (current === 'providers' ? null : 'providers'))}
                  >
                    <Settings aria-hidden="true" className="size-4" />
                    {t('onboarding.step2.providerSettings')}
                  </Button>
                </div>
                <DiscoveredAgents providers={providers ?? []} extra={additionalProviders ?? []} reload={reloadProviders} />
                {openPanel === 'providers' && (
                  <div
                    id="onboarding-providers-panel"
                    role="region"
                    aria-labelledby="onboarding-providers-trigger"
                    className="border-t border-border bg-surface p-3.5"
                  >
                    <ProvidersSettings realtime={realtime} compact onProvidersChange={handleProvidersChange} />
                  </div>
                )}
              </div>

              <div className="overflow-hidden rounded-card border border-border bg-card">
                <div className="flex flex-wrap items-center justify-between gap-3 px-3.5 py-3">
                  <div className="flex min-w-0 flex-wrap items-center gap-2">
                    <span className="text-ui font-semibold text-foreground">{t('onboarding.step2.jiraLabel')}</span>
                    <Chip tone={jiraChip.tone} icon={jiraChip.icon} spin={jiraChip.spin}>
                      {jiraChip.text}
                    </Chip>
                  </div>
                  <Button
                    id="onboarding-jira-trigger"
                    variant="secondary"
                    aria-expanded={openPanel === 'jira'}
                    aria-controls="onboarding-jira-panel"
                    onClick={() => setOpenPanel((current) => (current === 'jira' ? null : 'jira'))}
                  >
                    <Link2 aria-hidden="true" className="size-4" />
                    {t('onboarding.step2.jiraConnect')}
                  </Button>
                </div>
                {openPanel === 'jira' && (
                  <div
                    id="onboarding-jira-panel"
                    role="region"
                    aria-labelledby="onboarding-jira-trigger"
                    className="border-t border-border bg-surface p-3.5"
                  >
                    <JiraConnectPanel realtime={realtime} compact onConnectionChange={handleJiraChange} />
                  </div>
                )}
              </div>
            </div>

            {!fromWorkspace && (
              <label className="flex items-center gap-2 text-ui">
                <input type="checkbox" checked={compact} onChange={(e) => setCompact(e.target.checked)} />
                {t('settings.general.chatFirst')}
              </label>
            )}
            <footer className="flex flex-wrap items-center gap-2 border-t border-border pt-4">
              <Button variant="primary" onClick={() => {
                if (!fromWorkspace) {
                  setChatFirst(compact)
                }
                onLaunch()
              }} disabled={activeProject === null}>
                <Rocket aria-hidden="true" className="size-4" />
                {t('onboarding.step2.launch')}
              </Button>
              <Button variant="secondary" onClick={onLaunch} disabled={activeProject === null}>
                {t('onboarding.step2.later')}
              </Button>
            </footer>
          </div>
        </Card>
      </main>
    )
  }

  return (
    <main className="flex h-full items-start justify-center overflow-y-auto p-6">
      <Card as="section" aria-labelledby="onboarding-title" padding="none" className="w-full max-w-[640px] bg-surface p-6 sm:my-auto sm:p-8">
        <div className="flex flex-col gap-6">
          <header className="flex items-start gap-3.5">
            <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="mt-0.5 size-10 shrink-0" />
            <div className="flex min-w-0 flex-1 flex-col gap-1">
              <div className="flex items-center justify-between gap-2">
                <p className="text-ui font-medium text-muted-foreground">{t('onboarding.step1.eyebrow')}</p>
                {fromWorkspace && onCancel && (
                  <Button variant="ghost" className="h-8 px-3 text-ui" onClick={onCancel}>
                    <ArrowLeft aria-hidden="true" className="size-4" />
                    {t('common.back')}
                  </Button>
                )}
              </div>
              <h1 id="onboarding-title" className="font-serif text-heading font-medium leading-tight text-foreground">
                {fromWorkspace ? t('onboarding.step1.titleAdd') : t('onboarding.step1.titleWelcome')}
              </h1>
              <p className="text-ui text-muted-foreground">
                {fromWorkspace ? t('onboarding.step1.descAdd') : t('onboarding.step1.descWelcome')}
              </p>
            </div>
          </header>

          <div className="flex flex-col gap-3">
            {showSuggestion && pending?.repoRoot && (
              <div role="status" className="flex flex-wrap items-center gap-3 rounded-card border border-primary/40 bg-card p-3.5">
                <span className="flex min-w-0 flex-1 items-center gap-2 text-ui text-foreground">
                  <FolderGit2 aria-hidden="true" className="size-4 shrink-0 text-primary" />
                  <span className="min-w-0 break-all">
                    {t('onboarding.step1.detectedRepo')} <code className="font-mono">{pending.repoRoot}</code>
                    {pending.branch && (
                      <>
                        {' '}
                        {t('onboarding.step1.onBranch')} <code className="font-mono">{pending.branch}</code>
                      </>
                    )}
                  </span>
                </span>
                <span className="ml-auto flex shrink-0 gap-2">
                  <Button variant="secondary" disabled={busy !== null} onClick={() => void submit(pending.repoRoot!)}>
                    <Plus aria-hidden="true" className="size-4" />
                    {t('onboarding.step1.addThisProject')}
                  </Button>
                  <Button
                    variant="ghost"
                    onClick={() => {
                      void dismissSuggestion()
                      setState((s) => (s ? { ...s, pendingProject: null } : s))
                      setPath('')
                    }}
                  >
                    {t('onboarding.step1.notNow')}
                  </Button>
                </span>
              </div>
            )}

            <form
              className="flex flex-col gap-3"
              onSubmit={(e: FormEvent) => {
                e.preventDefault()
                void submit(path)
              }}
            >
              <div className="flex flex-col gap-1.5">
                <label htmlFor="project-path" className="text-ui font-medium text-foreground">
                  {t('onboarding.step1.repoFolderLabel')}
                </label>
                <div className="flex flex-wrap items-center gap-2">
                  <input
                    id="project-path"
                    value={path}
                    onChange={(e) => setPath(e.target.value)}
                    placeholder="C:\src\my-repo"
                    spellCheck={false}
                    autoComplete="off"
                    className={`${FIELD_INPUT_CLASS} min-w-0 flex-1 font-mono text-code`}
                  />
                  <Button variant="secondary" disabled={busy !== null} onClick={() => void browse()}>
                    {busy === 'browse' ? (
                      <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <FolderOpen aria-hidden="true" className="size-4" />
                    )}
                    {t('onboarding.step1.browse')}
                  </Button>
                </div>
              </div>

              {error && (
                <p role="alert" className="flex items-center gap-1.5 text-ui text-danger">
                  <XCircle aria-hidden="true" className="size-4 shrink-0" />
                  <span>
                    <InlineCodeText text={error} />
                  </span>
                </p>
              )}

              <div>
                <Button type="submit" variant="primary" disabled={busy !== null || !path.trim()}>
                  {busy === 'add' ? (
                    <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  ) : (
                    <Plus aria-hidden="true" className="size-4" />
                  )}
                  {t('onboarding.step1.addProject')}
                </Button>
              </div>
            </form>
          </div>

          <div className="flex flex-col gap-2">
            {loadError && (
              <p role="alert" className="flex items-center gap-1.5 text-ui text-danger">
                <XCircle aria-hidden="true" className="size-4 shrink-0" />
                <span>
                  <InlineCodeText text={loadError} />
                </span>
              </p>
            )}
            <Disclosure title={t('onboarding.step1.showDetails')} summary={envSummary}>
              <span role="status" className="sr-only">
                {copyAnnouncement}
              </span>
              {!state && !loadError && (
                <p className="flex items-center gap-2 text-ui text-muted-foreground">
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  <span>{t('onboarding.step1.checkingComputer')}</span>
                </p>
              )}
              {state && (
                <div className="flex flex-col gap-3">
                  {noAgentCliInstalled && (
                    <p className="flex items-center gap-1.5 text-ui text-warning">
                      <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                      <span>{t('onboarding.step1.noAgentCli')}</span>
                    </p>
                  )}
                  <ul className="flex flex-col gap-2.5 text-ui" aria-label={t('onboarding.step1.envChecksAria')}>
                    {state.checks.map((c) => (
                      <CheckRow
                        key={c.id}
                        check={c}
                        neutralMissing={AGENT_CLI_IDS.has(c.id) && anyAgentCliInstalled}
                        copied={copiedCheckId === c.id}
                        onCopy={(target) => void handleCopyFix(target)}
                      />
                    ))}
                  </ul>
                </div>
              )}
            </Disclosure>
          </div>
        </div>
      </Card>
    </main>
  )
}

function CheckRow({
  check,
  neutralMissing,
  copied,
  onCopy,
}: {
  check: EnvironmentCheck
  neutralMissing: boolean
  copied: boolean
  onCopy: (check: EnvironmentCheck) => void
}) {
  const t = useT()
  const isNeutral = neutralMissing && check.state === 'missing'
  const Icon = isNeutral ? CircleMinus : STATE[check.state].icon
  const tone = isNeutral ? 'text-muted-foreground' : STATE[check.state].tone
  const showFix = check.state !== 'ok' && Boolean(check.fix)

  return (
    <li aria-label={check.label} className="flex flex-col gap-1.5">
      <div className="flex items-center gap-2">
        <Icon aria-hidden="true" className={`size-4 shrink-0 ${tone}`} />
        <span className="text-foreground">{check.label}</span>
        {check.state === 'ok' && check.detail && (
          <span className="truncate font-mono text-code text-muted-foreground">{check.detail}</span>
        )}
        <span className={`ml-auto shrink-0 ${check.state === 'ok' ? 'text-muted-foreground' : tone}`}>{check.summary}</span>
      </div>
      {check.state !== 'ok' && check.detail && (
        <p className="ml-6 text-meta text-muted-foreground">{check.detail}</p>
      )}
      {showFix && check.fix && (
        <div className="ml-6 flex flex-wrap items-center gap-2 rounded-input border border-border bg-card px-2.5 py-1.5">
          <code className="min-w-0 flex-1 select-all break-all font-mono text-code text-foreground">{check.fix}</code>
          <Button
            variant="secondary"
            className="h-8 px-3 text-ui"
            aria-label={
              copied
                ? t('onboarding.step1.copiedCommandAria', { label: check.label })
                : t('onboarding.step1.copyCommandAria', { label: check.label })
            }
            onClick={() => onCopy(check)}
          >
            {copied ? (
              <Check aria-hidden="true" className="size-3.5 text-success" />
            ) : (
              <Copy aria-hidden="true" className="size-3.5" />
            )}
            {copied ? t('common.copied') : t('common.copy')}
          </Button>
        </div>
      )}
    </li>
  )
}
