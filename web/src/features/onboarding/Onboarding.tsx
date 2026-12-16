import { useEffect, useState, type FormEvent } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  CircleAlert,
  FolderGit2,
  FolderOpen,
  Loader2,
  Plus,
  Rocket,
  Settings,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button, Card, Chip, Disclosure, FIELD_INPUT_CLASS } from '../../components'
import { ApiError } from '../../lib/api'
import { addProject, dismissSuggestion, getOnboarding, pickFolder } from '../../lib/projects'
import { listProviders, type ProviderStatus } from '../../lib/providers'
import type { CheckState, EnvironmentCheck, OnboardingState, Project } from '../../lib/types'

const STATE: Record<CheckState, { icon: LucideIcon; tone: string }> = {
  ok: { icon: CheckCircle2, tone: 'text-success' },
  warning: { icon: AlertTriangle, tone: 'text-warning' },
  missing: { icon: CircleAlert, tone: 'text-warning' },
  error: { icon: XCircle, tone: 'text-danger' },
}

interface Props {
  projects: Project[]
  onProjectAdded: (p: Project) => void
  onLaunch: () => void
  onOpenProviders?: () => void
  /** Injected in tests. */
  load?: () => Promise<OnboardingState>
  loadProviders?: () => Promise<ProviderStatus[]>
}

function isProviderReady(p: ProviderStatus): boolean {
  return p.installed && (p.auth.state === 'loggedIn' || p.profiles.some((f) => f.isDefault && f.authMode === 'apiKey'))
}

function summarizeProviders(
  providers: ProviderStatus[] | null,
  checks: EnvironmentCheck[] | undefined,
): { icon: LucideIcon; tone: 'neutral' | 'success' | 'warning'; text: string; spin?: boolean } {
  if (providers !== null) {
    const ready = providers.filter(isProviderReady)

    if (ready.length > 0) {
      return {
        icon: CheckCircle2,
        tone: 'success',
        text: `Ready: ${ready.map((p) => p.displayName).join(', ')}`,
      }
    }

    const installed = providers.filter((p) => p.installed)

    if (installed.length > 0) {
      return {
        icon: AlertTriangle,
        tone: 'warning',
        text: `${installed.map((p) => p.displayName).join(', ')} detected · sign in or configure in Settings → Providers`,
      }
    }

    if (providers.some((p) => p.detectedAt !== null)) {
      return {
        icon: CircleAlert,
        tone: 'warning',
        text: 'No provider CLI detected · configure in Settings → Providers',
      }
    }
  }

  if (checks) {
    const detected = checks.filter((c) => (c.id === 'claude' || c.id === 'codex') && c.state === 'ok')

    if (detected.length > 0) {
      return {
        icon: CheckCircle2,
        tone: 'success',
        text: `${detected.map((c) => c.label).join(', ')} detected · manage in Settings → Providers`,
      }
    }

    return {
      icon: CircleAlert,
      tone: 'warning',
      text: 'Configure CLI sign-in and profiles in Settings → Providers',
    }
  }

  return {
    icon: Loader2,
    tone: 'neutral',
    text: 'Checking providers…',
    spin: true,
  }
}

function summarizeEnvironment(state: OnboardingState | null): string {
  if (!state) {
    return 'Checking environment…'
  }

  const total = state.checks.length
  const okCount = state.checks.filter((c) => c.state === 'ok').length

  if (okCount === total) {
    return `${okCount}/${total} checks passed`
  }

  const issues = total - okCount
  return `${okCount}/${total} passed · ${issues} ${issues === 1 ? 'note' : 'notes'}`
}

/** Warm Paper onboarding screen: 24px serif heading, one concise sentence, one primary pill action, doctor checks behind Disclosure. */
export function Onboarding({ projects, onProjectAdded, onLaunch, onOpenProviders, load = getOnboarding, loadProviders = listProviders }: Props) {
  const [state, setState] = useState<OnboardingState | null>(null)
  const [providers, setProviders] = useState<ProviderStatus[] | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [path, setPath] = useState('')
  const [busy, setBusy] = useState<'add' | 'browse' | null>(null)
  const [error, setError] = useState<string | null>(null)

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
          setLoadError('Could not run the environment check.')
        }
      })

    return () => {
      cancelled = true
    }
  }, [load])

  useEffect(() => {
    let cancelled = false

    loadProviders()
      .then((list) => {
        if (!cancelled && Array.isArray(list)) {
          setProviders(list)
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [loadProviders])

  const submit = async (value: string) => {
    if (!value.trim()) {
      return
    }

    setBusy('add')
    setError(null)

    try {
      const p = await addProject(value.trim())
      onProjectAdded(p)
      setPath('')
      setState((s) => (s ? { ...s, pendingProject: null, projectCount: s.projectCount + 1 } : s))
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'Could not add the project.')
    } finally {
      setBusy(null)
    }
  }

  const browse = async () => {
    setBusy('browse')
    setError(null)

    try {
      const { path: picked } = await pickFolder()

      if (picked) {
        setPath(picked)
      }
    } catch {
      setError('Could not open the folder picker. Paste the path instead.')
    } finally {
      setBusy(null)
    }
  }

  const pending = state?.pendingProject
  const showSuggestion = Boolean(pending && pending.repoRoot && !pending.alreadyAdded)
  const providerSummary = summarizeProviders(providers, state?.checks)
  const envSummary = summarizeEnvironment(state)

  return (
    <main className="flex min-h-full items-start justify-center overflow-y-auto p-6 sm:items-center">
      <Card as="section" aria-labelledby="onboarding-title" padding="none" className="w-full max-w-[640px] bg-surface p-6 sm:p-8">
        <div className="flex flex-col gap-6">
          <header className="flex items-start gap-3.5">
            <img src="/favicon.svg" alt="" className="mt-0.5 size-10 shrink-0" />
            <div className="flex flex-col gap-1">
              <h1 id="onboarding-title" className="font-serif text-[24px] font-medium leading-tight text-foreground">
                Welcome to KanbanShift
              </h1>
              <p className="text-[14px] text-muted-foreground">
                Add a local Git repository to turn Jira tickets into verified code with your installed AI agent.
              </p>
            </div>
          </header>

          <div className="flex flex-col gap-3">
            {showSuggestion && pending?.repoRoot && (
              <div role="status" className="flex flex-wrap items-center gap-3 rounded-card border border-primary/40 bg-card p-3.5">
                <span className="flex min-w-0 flex-1 items-center gap-2 text-[13px] text-foreground">
                  <FolderGit2 aria-hidden="true" className="size-4 shrink-0 text-primary" />
                  <span className="min-w-0 break-all">
                    Detected repository <code className="font-mono">{pending.repoRoot}</code>
                    {pending.branch && (
                      <>
                        {' '}
                        on <code className="font-mono">{pending.branch}</code>
                      </>
                    )}
                  </span>
                </span>
                <span className="ml-auto flex shrink-0 gap-2">
                  <Button variant="secondary" disabled={busy !== null} onClick={() => void submit(pending.repoRoot!)}>
                    <Plus aria-hidden="true" className="size-4" />
                    Add this project
                  </Button>
                  <Button
                    variant="ghost"
                    onClick={() => {
                      void dismissSuggestion()
                      setState((s) => (s ? { ...s, pendingProject: null } : s))
                      setPath('')
                    }}
                  >
                    Not now
                  </Button>
                </span>
              </div>
            )}

            <form
              className="flex flex-wrap items-center gap-2"
              onSubmit={(e: FormEvent) => {
                e.preventDefault()
                void submit(path)
              }}
            >
              <label htmlFor="project-path" className="sr-only">
                Repository folder
              </label>
              <input
                id="project-path"
                value={path}
                onChange={(e) => setPath(e.target.value)}
                placeholder="C:\src\my-repo"
                spellCheck={false}
                autoComplete="off"
                className={`${FIELD_INPUT_CLASS} min-w-0 flex-1 font-mono text-[12.5px]`}
              />
              <Button variant="secondary" disabled={busy !== null} onClick={() => void browse()}>
                {busy === 'browse' ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <FolderOpen aria-hidden="true" className="size-4" />
                )}
                Browse
              </Button>
              <Button type="submit" variant="secondary" disabled={busy !== null || !path.trim()}>
                {busy === 'add' ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Plus aria-hidden="true" className="size-4" />
                )}
                Add
              </Button>
            </form>

            {error && (
              <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
                <XCircle aria-hidden="true" className="size-4 shrink-0" />
                <span>{error}</span>
              </p>
            )}

            {projects.length > 0 && (
              <ul aria-label="Projects" className="flex flex-col gap-2">
                {projects.map((p) => (
                  <li key={p.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-card px-3.5 py-2.5 text-[13px]">
                    <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                    <span className="font-semibold text-foreground">{p.name}</span>
                    <code className="truncate font-mono text-[12.5px] text-muted-foreground">{p.repoPath}</code>
                    {p.inSyncedFolder && (
                      <span className="ml-auto inline-flex items-center gap-1 text-[12px] text-warning">
                        <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                        <span>Synced folder (OneDrive/Dropbox) — git may be slow or hit file locks</span>
                      </span>
                    )}
                  </li>
                ))}
              </ul>
            )}
          </div>

          <div className="flex flex-wrap items-center justify-between gap-3 rounded-card border border-border bg-card px-3.5 py-3">
            <Chip tone={providerSummary.tone} icon={providerSummary.icon} spin={providerSummary.spin}>
              {providerSummary.text}
            </Chip>
            {onOpenProviders && (
              <Button variant="secondary" onClick={onOpenProviders}>
                <Settings aria-hidden="true" className="size-4" />
                Provider settings
              </Button>
            )}
          </div>

          <div className="flex flex-col gap-2">
            {loadError && (
              <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
                <XCircle aria-hidden="true" className="size-4 shrink-0" />
                <span>{loadError}</span>
              </p>
            )}
            <Disclosure title="Show details" summary={envSummary}>
              {!state && !loadError && (
                <p className="flex items-center gap-2 text-[13px] text-muted-foreground">
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  <span>Checking Windows, Git and agent CLIs…</span>
                </p>
              )}
              {state && (
                <ul className="flex flex-col gap-2 text-[13px]" aria-label="Environment checks">
                  {state.checks.map((c) => (
                    <CheckRow key={c.id} check={c} />
                  ))}
                </ul>
              )}
            </Disclosure>
          </div>

          <div className="flex flex-col items-start gap-2">
            <Button variant="primary" onClick={onLaunch} disabled={projects.length === 0}>
              <Rocket aria-hidden="true" className="size-4" />
              Launch Workspace
            </Button>
            {projects.length === 0 && <p className="text-[13px] text-muted-foreground">Add a project to continue. Jira can be connected later in Settings.</p>}
          </div>
        </div>
      </Card>
    </main>
  )
}

function CheckRow({ check }: { check: EnvironmentCheck }) {
  const { icon: Icon, tone } = STATE[check.state]

  return (
    <li className="flex flex-col">
      <div className="flex items-center gap-2">
        <Icon aria-hidden="true" className={`size-4 shrink-0 ${tone}`} />
        <span className="text-foreground">{check.label}</span>
        {check.detail && <span className="truncate font-mono text-[12px] text-muted-foreground">{check.detail}</span>}
        <span className={`ml-auto shrink-0 ${check.state === 'ok' ? 'text-muted-foreground' : tone}`}>{check.summary}</span>
      </div>
      {check.fix && check.state !== 'ok' && (
        <code className="ml-6 mt-0.5 select-all break-all font-mono text-[12px] text-muted-foreground">{check.fix}</code>
      )}
    </li>
  )
}
