import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { AlertTriangle, CheckCircle2, CircleAlert, FolderGit2, FolderOpen, Loader2, Plus, Rocket, Settings, XCircle, type LucideIcon } from 'lucide-react'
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
): { icon: LucideIcon; tone: string; text: string; spin?: boolean } {
  if (providers !== null) {
    const ready = providers.filter(isProviderReady)

    if (ready.length > 0) {
      return {
        icon: CheckCircle2,
        tone: 'text-success',
        text: `Ready: ${ready.map((p) => p.displayName).join(', ')}`,
      }
    }

    const installed = providers.filter((p) => p.installed)

    if (installed.length > 0) {
      return {
        icon: AlertTriangle,
        tone: 'text-warning',
        text: `${installed.map((p) => p.displayName).join(', ')} detected · sign in or configure in Settings → Providers`,
      }
    }

    if (providers.some((p) => p.detectedAt !== null)) {
      return {
        icon: CircleAlert,
        tone: 'text-warning',
        text: 'No provider CLI detected · configure in Settings → Providers',
      }
    }
  }

  if (checks) {
    const detected = checks.filter((c) => (c.id === 'claude' || c.id === 'codex') && c.state === 'ok')

    if (detected.length > 0) {
      return {
        icon: CheckCircle2,
        tone: 'text-success',
        text: `${detected.map((c) => c.label).join(', ')} detected · manage in Settings → Providers`,
      }
    }

    return {
      icon: CircleAlert,
      tone: 'text-warning',
      text: 'Configure CLI sign-in and profiles in Settings → Providers',
    }
  }

  return {
    icon: Loader2,
    tone: 'text-muted-foreground',
    text: 'Checking providers…',
    spin: true,
  }
}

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
    if (!value.trim()) return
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
      if (picked) setPath(picked)
    } catch {
      setError('Could not open the folder picker. Paste the path instead.')
    } finally {
      setBusy(null)
    }
  }

  const pending = state?.pendingProject
  const showSuggestion = pending && pending.repoRoot && !pending.alreadyAdded
  const providerBadge = summarizeProviders(providers, state?.checks)
  const ProviderIcon = providerBadge.icon

  return (
    <main className="flex min-h-full items-start justify-center overflow-y-auto p-6 sm:items-center">
      <section aria-labelledby="onboarding-title" className="w-full max-w-[720px] rounded-[12px] border border-border bg-surface p-6 shadow-sm">
        <header className="flex items-center gap-3 border-b border-border pb-4">
          <img src="/favicon.svg" alt="" className="size-10" />
          <div>
            <h1 id="onboarding-title" className="font-serif text-[22px] font-medium leading-tight">
              KanbanShift
            </h1>
            <p className="text-muted-foreground">Welcome to your AI workspace</p>
          </div>
        </header>

        <Section title="Environment check">
          {!state && !loadError && (
            <p className="flex items-center gap-2 text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Checking Windows, Git and agent CLIs…
            </p>
          )}
          {loadError && <p className="text-danger">{loadError}</p>}
          {state && (
            <ul className="flex flex-col gap-2" aria-label="Environment checks">
              {state.checks.map((c) => (
                <CheckRow key={c.id} check={c} />
              ))}
            </ul>
          )}
        </Section>

        <Section>
          <ActionRow title="Connect Jira" subtitle="Atlassian Remote MCP — OAuth or API token" note="Optional · open Jira tickets after launch">
            {null}
          </ActionRow>
          <ActionRow
            title="AI Providers"
            subtitle="Uses your installed Claude Code / Codex — subscription or API key"
            note={
              <span className={`inline-flex items-center gap-1 ${providerBadge.tone}`}>
                <ProviderIcon aria-hidden="true" className={`size-3.5 shrink-0 ${providerBadge.spin ? 'animate-spin motion-reduce:animate-none' : ''}`} />
                <span>{providerBadge.text}</span>
              </span>
            }
          >
            <OutlineButton icon={Settings} onClick={() => onOpenProviders?.()}>
              Provider settings
            </OutlineButton>
          </ActionRow>

          <div className="flex flex-col gap-2">
            <ActionRow title="Add Project" subtitle="Select a local Git repository">
              <OutlineButton onClick={() => void browse()} disabled={busy !== null} icon={busy === 'browse' ? Loader2 : FolderOpen} spin={busy === 'browse'}>
                Browse
              </OutlineButton>
            </ActionRow>

            {showSuggestion && (
              <div role="status" className="flex flex-wrap items-center gap-2 rounded-card border border-primary/50 bg-primary/10 px-3 py-2">
                <span className="flex min-w-0 flex-1 items-center gap-2">
                <FolderGit2 aria-hidden="true" className="size-4 shrink-0 text-link" />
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
                  <OutlineButton onClick={() => void submit(pending.repoRoot!)} disabled={busy !== null} icon={Plus}>
                    Add this project
                  </OutlineButton>
                  <OutlineButton
                    onClick={() => {
                      void dismissSuggestion()
                      setState((s) => (s ? { ...s, pendingProject: null } : s))
                      setPath('')
                    }}
                  >
                    Not now
                  </OutlineButton>
                </span>
              </div>
            )}

            <form
              className="flex gap-2"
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
                className="h-8 min-w-0 flex-1 rounded-card border border-border bg-background px-2 font-mono text-[12px] placeholder:text-muted-foreground"
              />
              <OutlineButton type="submit" disabled={busy !== null || !path.trim()} icon={busy === 'add' ? Loader2 : Plus} spin={busy === 'add'}>
                Add
              </OutlineButton>
            </form>
            {error && (
              <p role="alert" className="flex items-center gap-1 text-danger">
                <XCircle aria-hidden="true" className="size-4" /> {error}
              </p>
            )}

            {projects.length > 0 && (
              <ul aria-label="Projects" className="flex flex-col gap-1">
                {projects.map((p) => (
                  <li key={p.id} className="flex flex-wrap items-center gap-2 rounded-card bg-muted/60 px-3 py-1.5">
                    <CheckCircle2 aria-hidden="true" className="size-4 text-success" />
                    <span className="font-semibold">{p.name}</span>
                    <code className="truncate font-mono text-[12px] text-muted-foreground">{p.repoPath}</code>
                    {p.inSyncedFolder && (
                      <span className="ml-auto inline-flex items-center gap-1 text-[12px] text-warning">
                        <AlertTriangle aria-hidden="true" className="size-3.5" /> Synced folder (OneDrive/Dropbox) — git may be slow or hit file locks
                      </span>
                    )}
                  </li>
                ))}
              </ul>
            )}
          </div>
        </Section>

        <button
          type="button"
          onClick={onLaunch}
          disabled={projects.length === 0}
          className="mt-2 inline-flex h-10 w-full items-center justify-center gap-2 rounded-[8px] bg-primary font-semibold text-primary-foreground transition-opacity duration-150 hover:opacity-90 disabled:cursor-not-allowed disabled:opacity-50"
        >
          <Rocket aria-hidden="true" className="size-4" />
          Launch Workspace
        </button>
        {projects.length === 0 && <p className="mt-2 text-center text-[12px] text-muted-foreground">Add a project to continue.</p>}
      </section>
    </main>
  )
}

function Section({ title, children }: { title?: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-3 border-b border-border py-4">
      {title && <h2 className="text-[14px] font-semibold">{title}</h2>}
      {children}
    </div>
  )
}

function CheckRow({ check }: { check: EnvironmentCheck }) {
  const { icon: Icon, tone } = STATE[check.state]
  return (
    <li className="flex flex-col">
      <div className="flex items-center gap-2">
        <Icon aria-hidden="true" className={`size-4 shrink-0 ${tone}`} />
        <span>{check.label}</span>
        {check.detail && <span className="truncate font-mono text-[12px] text-muted-foreground">{check.detail}</span>}
        <span className={`ml-auto shrink-0 ${check.state === 'ok' ? 'text-muted-foreground' : tone}`}>{check.summary}</span>
      </div>
      {check.fix && check.state !== 'ok' && (
        <code className="ml-6 mt-0.5 select-all break-all font-mono text-[12px] text-muted-foreground">{check.fix}</code>
      )}
    </li>
  )
}

function ActionRow({ title, subtitle, note, children }: { title: string; subtitle: string; note?: ReactNode; children: ReactNode }) {
  return (
    <div className="flex items-center gap-3">
      <div className="min-w-0 flex-1">
        <div className="font-semibold">{title}</div>
        <div className="flex flex-wrap items-center gap-x-2 gap-y-1 text-muted-foreground">
          <span>{subtitle}</span>
          {note && <span className="inline-flex items-center rounded-badge bg-muted px-1.5 py-px text-[12px]">{note}</span>}
        </div>
      </div>
      {children}
    </div>
  )
}

function OutlineButton({
  children,
  icon: Icon,
  spin,
  type = 'button',
  ...rest
}: { children: ReactNode; icon?: LucideIcon; spin?: boolean; type?: 'button' | 'submit'; onClick?: () => void; disabled?: boolean }) {
  return (
    <button
      type={type}
      {...rest}
      className="inline-flex h-8 shrink-0 items-center gap-1.5 rounded-full border border-border px-3 font-semibold text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:text-muted-foreground disabled:hover:bg-transparent"
    >
      {Icon && <Icon aria-hidden="true" className={`size-4 ${spin ? 'animate-spin' : ''}`} />}
      {children}
    </button>
  )
}
