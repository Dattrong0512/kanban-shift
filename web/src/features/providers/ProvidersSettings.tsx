import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { QuotaMeter } from '../../components/QuotaMeter'
import { AlertTriangle, Bot, CheckCircle2, CircleHelp, KeyRound, Loader2, LogIn, Plus, RefreshCw, Star, Trash2, XCircle, type LucideIcon } from 'lucide-react'
import { api, ApiError } from '../../lib/api'
import {
  addProfile,
  deleteProfile,
  listProviders,
  openProviderLogin,
  refreshProvider,
  setProviderPath,
  updateProfile,
  type AuthState,
  type ProviderStatus,
} from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

const input = 'h-8 rounded-card border border-border bg-background px-2'
const primaryButton =
  'inline-flex h-8 items-center justify-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50'
const secondaryButton = 'inline-flex h-8 items-center justify-center gap-1.5 rounded-card border border-border px-3 font-semibold disabled:opacity-50'
const iconButton = 'inline-flex size-7 items-center justify-center rounded-card border border-border disabled:opacity-50'

const AUTH: Record<AuthState, { icon: LucideIcon; label: string; tone: string }> = {
  loggedIn: { icon: CheckCircle2, label: 'Signed in', tone: 'text-success' },
  loggedOut: { icon: XCircle, label: 'Signed out', tone: 'text-danger' },
  expired: { icon: AlertTriangle, label: 'Sign-in expired', tone: 'text-warning' },
  unknown: { icon: CircleHelp, label: 'Unknown', tone: 'text-muted-foreground' },
}

const EVENTS = ['ProviderChanged'] as const

function message(e: unknown, fallback: string) {
  return e instanceof ApiError ? e.message : fallback
}

/** Settings → Providers (M4a): detection, login state, executable override and profiles. */
export function ProvidersSettings({ realtime = null, embedded = false }: { realtime?: Realtime | null; embedded?: boolean }) {
  const [providers, setProviders] = useState<ProviderStatus[] | null>(null)
  const [failure, setFailure] = useState<string | null>(null)

  const load = useCallback(() => {
    listProviders()
      .then(setProviders)
      .catch((e: unknown) => setFailure(message(e, 'Could not load providers.')))
  }, [])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, EVENTS, null, load)

  const replace = (next: ProviderStatus) => {
    setProviders((list) => (list ?? []).map((p) => (p.kind === next.kind ? next : p)))
  }

  const content = (
    <div className="flex max-w-4xl flex-col gap-4">
      {!embedded && <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Settings</h1>}
      {failure && (
        <p role="alert" className="text-danger">
          {failure}
        </p>
      )}
      {!providers && !failure && <p className="text-muted-foreground">Loading providers…</p>}
      {providers?.map((p) => <ProviderCard key={p.kind} provider={p} onChange={replace} onReload={load} />)}
      <AdditionalProviders />
    </div>
  )

  if (embedded) {
    return content
  }

  return (
    <div className="flex h-full flex-col overflow-auto">
      <div className="p-6">{content}</div>
    </div>
  )
}

function ProviderCard({ provider: p, onChange, onReload }: { provider: ProviderStatus; onChange: (p: ProviderStatus) => void; onReload: () => void }) {
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [note, setNote] = useState<string | null>(null)
  const [path, setPath] = useState(p.pathOverridden ? (p.executablePath ?? '') : '')
  const auth = AUTH[p.auth.state]
  const AuthIcon = auth.icon

  const run = async (name: string, action: () => Promise<unknown>) => {
    setBusy(name)
    setFailure(null)
    setNote(null)

    try {
      await action()
    } catch (e) {
      setFailure(message(e, 'The request failed.'))
    } finally {
      setBusy(null)
    }
  }

  const refresh = () => run('refresh', async () => onChange(await refreshProvider(p.kind)))

  const savePath = (e: FormEvent) => {
    e.preventDefault()
    void run('path', async () => onChange(await setProviderPath(p.kind, path)))
  }

  const login = () =>
    run('login', async () => {
      await openProviderLogin(p.kind)
      setNote('A console window opened with the official login command. Finish there, then select Refresh.')
    })

  return (
    <section aria-label={p.displayName} className="rounded-card border border-border bg-surface">
      <h2 className="flex items-center gap-2 border-b border-border px-3 py-2 text-[14px] font-semibold">
        <Bot aria-hidden="true" className="size-4" /> {p.displayName}
        <span className="ml-auto">
          <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void refresh()}>
            {busy === 'refresh' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <RefreshCw aria-hidden="true" className="size-4" />}
            Refresh
          </button>
        </span>
      </h2>
      <div className="flex flex-col gap-3 p-3">
        {!p.installed ? (
          <p>
            Not detected.{' '}
            <span className="text-muted-foreground">
              Install with <code className="rounded-md bg-muted px-1">{p.installHint}</code> or set the executable below.
            </span>
          </p>
        ) : (
          <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1">
            <dt className="text-muted-foreground">Executable</dt>
            <dd className="truncate" title={p.executablePath ?? ''}>
              {p.executablePath}
            </dd>
            <dt className="text-muted-foreground">Version</dt>
            <dd>
              {p.version ?? 'unknown'}{' '}
              {!p.versionVerified && (
                <span className="inline-flex items-center gap-1 text-warning">
                  <AlertTriangle aria-hidden="true" className="size-3.5" /> Not verified (tested with {p.verifiedVersion})
                </span>
              )}
            </dd>
            <dt className="text-muted-foreground">Sign-in</dt>
            <dd className="flex flex-wrap items-center gap-2">
              <span className={`inline-flex items-center gap-1 ${auth.tone}`}>
                <AuthIcon aria-hidden="true" className="size-4" /> {auth.label}
              </span>
              {p.auth.account && <span>{p.auth.account}</span>}
              {p.auth.plan && <span className="rounded-badge border border-border px-1 text-[12px]">{p.auth.plan}</span>}
            </dd>
            {p.auth.detail && (
              <>
                <dt className="sr-only">Detail</dt>
                <dd className="col-span-2 text-muted-foreground">{p.auth.detail}</dd>
              </>
            )}
            {p.sandboxStatus && (
              <>
                <dt className="text-muted-foreground">Sandbox</dt>
                <dd>{p.sandboxStatus}</dd>
              </>
            )}
            {p.quota && (
              <>
                <dt className="text-muted-foreground">Usage</dt>
                <dd>
                  <QuotaMeter quota={p.quota} />
                </dd>
              </>
            )}
          </dl>
        )}

        {p.installed && p.auth.state !== 'loggedIn' && (
          <div className="flex flex-wrap items-center gap-2">
            <button type="button" className={primaryButton} disabled={busy !== null} onClick={() => void login()}>
              <LogIn aria-hidden="true" className="size-4" /> Sign in
            </button>
            <span className="text-muted-foreground">
              or run <code className="rounded-md bg-muted px-1">{p.loginCommand}</code>
            </span>
          </div>
        )}

        <form onSubmit={savePath} aria-label={`${p.displayName} executable`} className="flex flex-wrap items-end gap-2">
          <label className="flex min-w-64 flex-1 flex-col gap-1 text-[12px] text-muted-foreground">
            Executable override (leave empty to auto-detect)
            <input className={input} value={path} placeholder="C:\path\to\tool.exe" onChange={(e) => setPath(e.target.value)} />
          </label>
          <button type="submit" className={secondaryButton} disabled={busy !== null}>
            Save path
          </button>
        </form>

        <Profiles provider={p} busy={busy !== null} run={run} onReload={onReload} />

        {note && <p role="status">{note}</p>}
        {failure && (
          <p role="alert" className="text-danger">
            {failure}
          </p>
        )}
      </div>
    </section>
  )
}

function Profiles({
  provider: p,
  busy,
  run,
  onReload,
}: {
  provider: ProviderStatus
  busy: boolean
  run: (name: string, action: () => Promise<unknown>) => Promise<void>
  onReload: () => void
}) {
  const [adding, setAdding] = useState(false)
  const [name, setName] = useState('')
  const [apiKey, setApiKey] = useState('')
  const [model, setModel] = useState('')
  const canUseKey = p.kind === 'claudeCode'

  const submit = (e: FormEvent) => {
    e.preventDefault()
    void run('add', async () => {
      await addProfile(p.kind, {
        name,
        authMode: canUseKey && apiKey.length > 0 ? 'apiKey' : 'subscription',
        apiKey: apiKey.length > 0 ? apiKey : undefined,
        defaultModel: model || undefined,
      })
      setName('')
      setApiKey('')
      setModel('')
      setAdding(false)
      onReload()
    })
  }

  return (
    <div className="flex flex-col gap-2">
      <h3 className="text-[13px] font-semibold">Profiles</h3>
      <ul aria-label={`${p.displayName} profiles`} className="flex flex-col divide-y divide-border/60 rounded-card border border-border">
        {p.profiles.map((profile) => (
          <li key={profile.id} className="flex flex-wrap items-center gap-2 px-2 py-1.5">
            <span className="font-semibold">{profile.name}</span>
            <span className="rounded-badge border border-border px-1 text-[12px]">
              {profile.authMode === 'apiKey' ? (
                <span className="inline-flex items-center gap-1">
                  <KeyRound aria-hidden="true" className="size-3" /> API key
                </span>
              ) : (
                'Subscription'
              )}
            </span>
            {profile.isDefault && (
              <span className="inline-flex items-center gap-1 text-[12px] text-success">
                <Star aria-hidden="true" className="size-3" /> Default
              </span>
            )}
            <label className="ml-auto flex items-center gap-1 text-[12px] text-muted-foreground">
              Model
              <select
                className={input}
                aria-label={`Model for ${profile.name}`}
                value={profile.defaultModel ?? ''}
                disabled={busy}
                onChange={(e) => void run('model', async () => {
                  await updateProfile(profile.id, { defaultModel: e.target.value })
                  onReload()
                })}
              >
                <option value="">Provider default</option>
                {p.models.map((m) => (
                  <option key={m.id} value={m.id}>
                    {m.displayName}
                  </option>
                ))}
              </select>
            </label>
            {!profile.isDefault && (
              <>
                <button
                  type="button"
                  className={secondaryButton}
                  disabled={busy}
                  onClick={() => void run('default', async () => {
                    await updateProfile(profile.id, { isDefault: true })
                    onReload()
                  })}
                >
                  Make default
                </button>
                <button
                  type="button"
                  className={iconButton}
                  aria-label={`Remove profile ${profile.name}`}
                  disabled={busy}
                  onClick={() => void run('delete', async () => {
                    await deleteProfile(profile.id)
                    onReload()
                  })}
                >
                  <Trash2 aria-hidden="true" className="size-4" />
                </button>
              </>
            )}
          </li>
        ))}
      </ul>
      {!adding ? (
        <button type="button" className={`${secondaryButton} self-start`} onClick={() => setAdding(true)}>
          <Plus aria-hidden="true" className="size-4" /> Add profile
        </button>
      ) : (
        <form onSubmit={submit} aria-label={`New ${p.displayName} profile`} className="grid gap-2 sm:grid-cols-[repeat(3,minmax(0,1fr))_auto]">
          <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
            Name
            <input className={input} required maxLength={60} value={name} onChange={(e) => setName(e.target.value)} />
          </label>
          {canUseKey ? (
            <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
              API key (optional, stored in Windows Credential Manager)
              <input className={input} type="password" autoComplete="off" value={apiKey} onChange={(e) => setApiKey(e.target.value)} />
            </label>
          ) : (
            <p className="self-end text-[12px] text-muted-foreground">Codex profiles use KanbanShift's Codex sign-in.</p>
          )}
          <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
            Model
            <select className={input} value={model} onChange={(e) => setModel(e.target.value)}>
              <option value="">Provider default</option>
              {p.models.map((m) => (
                <option key={m.id} value={m.id}>
                  {m.displayName}
                </option>
              ))}
            </select>
          </label>
          <div className="flex items-end gap-2">
            <button type="submit" className={primaryButton} disabled={busy}>
              Add
            </button>
            <button type="button" className={secondaryButton} onClick={() => setAdding(false)}>
              Cancel
            </button>
          </div>
        </form>
      )}
    </div>
  )
}

interface Readiness {
  name: string
  installed: boolean
  version: string | null
  jsonEvents: boolean
  planMode: boolean
  blockedReason: string
}

function AdditionalProviders() {
  const [checks, setChecks] = useState<Readiness[]>([])
  const [checking, setChecking] = useState(false)
  const [failed, setFailed] = useState(false)
  const check = async () => {
    setChecking(true)
    setFailed(false)
    setChecks([])
    try {
      setChecks(await api<Readiness[]>('/api/providers/check-additional', { method: 'POST' }))
    } catch {
      setFailed(true)
    } finally {
      setChecking(false)
    }
  }

  return (
    <section aria-label="Additional CLI checks" className="flex flex-col gap-2 rounded-card border border-border p-4">
      <h2 className="font-semibold">Gemini CLI and OpenCode</h2>
      <p>Check installed versions and command flags. This runs help commands outside the project. Ticket sessions remain blocked.</p>
      <button className={secondaryButton + ' self-start'} disabled={checking} onClick={() => void check()}>
        <RefreshCw size={14} /> {checking ? 'Checking…' : 'Check additional CLIs'}
      </button>
      {failed && <p role="alert">Could not check additional CLIs.</p>}
      <div aria-live="polite">
        {checks.map((entry) => (
          <div key={entry.name} className="mt-2">
            <strong>{entry.name} {entry.version}</strong>
            {entry.installed && <p>JSON events {entry.jsonEvents ? 'detected' : 'unknown'} · Read-only plan flag {entry.planMode ? 'detected' : 'unknown'}</p>}
            <p><AlertTriangle className="inline text-warning" size={14} /> Blocked · {entry.blockedReason}</p>
          </div>
        ))}
      </div>
    </section>
  )
}
