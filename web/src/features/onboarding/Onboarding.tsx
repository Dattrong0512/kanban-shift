import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { AlertTriangle, CheckCircle2, CircleAlert, FolderGit2, FolderOpen, Loader2, Plus, Rocket, XCircle, type LucideIcon } from 'lucide-react'
import { ApiError } from '../../lib/api'
import { addProject, dismissSuggestion, getOnboarding, pickFolder } from '../../lib/projects'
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
  /** Injected in tests. */
  load?: () => Promise<OnboardingState>
}

export function Onboarding({ projects, onProjectAdded, onLaunch, load = getOnboarding }: Props) {
  const [state, setState] = useState<OnboardingState | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [path, setPath] = useState('')
  const [busy, setBusy] = useState<'add' | 'browse' | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    load()
      .then((s) => {
        if (cancelled) return
        setState(s)
        if (s.pendingProject?.repoRoot && !s.pendingProject.alreadyAdded) setPath(s.pendingProject.repoRoot)
      })
      .catch(() => !cancelled && setLoadError('Could not run the environment check.'))
    return () => {
      cancelled = true
    }
  }, [load])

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
            title="Connect AI Provider"
            subtitle="Uses your installed Claude Code / Codex — subscription or API key"
            note="Sign-in status and profiles in M4"
          >
            <OutlineButton disabled>Connect</OutlineButton>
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

function ActionRow({ title, subtitle, note, children }: { title: string; subtitle: string; note?: string; children: ReactNode }) {
  return (
    <div className="flex items-center gap-3">
      <div className="min-w-0 flex-1">
        <div className="font-semibold">{title}</div>
        <div className="text-muted-foreground">
          {subtitle}
          {note && <span className="ml-2 rounded-badge bg-muted px-1.5 py-px text-[12px]">{note}</span>}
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
