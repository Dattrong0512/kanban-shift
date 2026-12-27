import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { QuotaMeter } from './QuotaMeter'
import { ProviderSignIn } from './ProviderSignIn'
import { LongLivedSignIn } from './LongLivedSignIn'
import { ProviderTest } from './ProviderTest'
import { ConcurrencyLimitsCard } from './ConcurrencyLimitsCard'
import { filterVisibleModels, formatModelOptionLabel } from './ModelEffortPicker'
import { ModelNotice } from './ModelNotice'
import { AlertTriangle, CheckCircle2, CircleHelp, KeyRound, Loader2, LogIn, Plus, RefreshCw, Star, Trash2, XCircle, type LucideIcon } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import {
  addProfile,
  checkAdditionalProviders,
  deleteProfile,
  isProviderChecking,
  listAdditionalProviders,
  listProviders,
  openProviderLogin,
  refreshProvider,
  setAdditionalProviderPath,
  setProviderPath,
  updateProfile,
  type AdditionalCliReadiness,
  type AuthState,
  type ProviderStatus,
} from './providerApi'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'
import { isMac, secretStore } from '../../lib/platform'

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

export interface ProvidersSettingsProps {
  realtime?: Realtime | null
  embedded?: boolean
  compact?: boolean
  onProvidersChange?: (providers: ProviderStatus[]) => void
}

/** Settings -> Providers (M4a): detection, login state, executable override, profiles, and Gemini CLI checks. */
export function ProvidersSettings({
  realtime = null,
  embedded = false,
  compact = false,
  onProvidersChange,
}: ProvidersSettingsProps) {
  const [providers, setProviders] = useState<ProviderStatus[] | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const onProvidersChangeRef = useRef(onProvidersChange)
  const requestId = useRef(0)
  const isEmbedded = embedded || compact

  useEffect(() => {
    onProvidersChangeRef.current = onProvidersChange
  }, [onProvidersChange])

  useEffect(() => {
    if (providers !== null) {
      onProvidersChangeRef.current?.(providers)
    }
  }, [providers])

  const load = useCallback(() => {
    const id = ++requestId.current
    listProviders()
      .then((list) => {
        if (requestId.current === id) {
          setProviders(list)
          setFailure(null)
        }
      })
      .catch((e: unknown) => {
        if (requestId.current === id) {
          setFailure(apiErrorMessage(e, 'Could not load providers.'))
        }
      })
  }, [])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, EVENTS, null, load)
  useTabReturnRefresh(load, true)

  const replace = (next: ProviderStatus) => {
    // A focus event also refreshes the list. Its older snapshot must not undo the CLI status check.
    requestId.current++
    setProviders((list) => (list ?? []).map((p) => (p.kind === next.kind ? next : p)))
  }

  const content = (
    <div className={compact ? 'flex min-w-0 flex-col gap-3' : 'flex max-w-4xl flex-col gap-4'}>
      {!isEmbedded && <h1 className="font-serif text-heading font-medium leading-tight text-foreground">Settings</h1>}
      {failure && (
        <p role="alert" className="text-danger">
          <InlineCodeText text={failure} />
        </p>
      )}
      {!providers && !failure && (
        <p role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin motion-reduce:animate-none" />
          <span>Checking…</span>
        </p>
      )}
      {!compact && <ConcurrencyLimitsCard realtime={realtime} />}
      {providers?.map((p) => (
        <ProviderCard key={p.kind} provider={p} compact={compact} onChange={replace} onReload={load} />
      ))}
      <AdditionalProviders compact={compact} />
    </div>
  )

  if (isEmbedded) {
    return content
  }

  return (
    <div className="flex h-full flex-col overflow-auto">
      <div className="p-6">{content}</div>
    </div>
  )
}

function ProviderCard({
  provider: p,
  compact,
  onChange,
  onReload,
}: {
  provider: ProviderStatus
  compact: boolean
  onChange: (p: ProviderStatus) => void
  onReload: () => void
}) {
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [note, setNote] = useState<string | null>(null)
  const [awaitingLogin, setAwaitingLogin] = useState(false)
  const [path, setPath] = useState(p.pathOverridden ? (p.executablePath ?? '') : '')
  const auth = AUTH[p.auth.state]
  const AuthIcon = auth.icon
  const isChecking = isProviderChecking(p)

  const run = async (name: string, action: () => Promise<unknown>) => {
    setBusy(name)
    setFailure(null)
    setNote(null)

    try {
      await action()
    } catch (e) {
      setFailure(apiErrorMessage(e, 'The request failed.'))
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
      setAwaitingLogin(true)
      setNote('A console window opened with the official login command. Sign-in status refreshes automatically when you return here.')
    })

  useTabReturnRefresh(
    () => {
      if (busy === null) {
        void refresh()
      }
    },
    awaitingLogin && p.installed && p.auth.state !== 'loggedIn',
  )

  return (
    <section aria-label={p.displayName} className={`min-w-0 rounded-card border border-border ${compact ? 'bg-card' : 'bg-surface'}`}>
      <h2 className="flex flex-wrap items-center gap-2 border-b border-border px-3 py-2 text-ui font-semibold">
        <AgentIcon provider={p.kind} className="size-4 shrink-0" /> {p.displayName}
        <span className="ml-auto">
          <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void refresh()}>
            {busy === 'refresh' ? (
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            ) : (
              <RefreshCw aria-hidden="true" className="size-4" />
            )}
            Refresh
          </button>
        </span>
      </h2>
      <div className="flex flex-col gap-3 p-3">
        {isChecking ? (
          <p role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin motion-reduce:animate-none" />
            <span>Checking…</span>
          </p>
        ) : !p.installed ? (
          <p>
            Not detected.{' '}
            <span className="text-muted-foreground">
              Install with <code className="break-all rounded-md bg-muted px-1 font-mono text-code">{p.installHint}</code> or set the executable below.
            </span>
          </p>
        ) : (
          <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1">
            <dt className="text-muted-foreground">Executable</dt>
            <dd className="min-w-0 truncate" title={p.executablePath ?? ''}>
              {p.executablePath}
            </dd>
            <dt className="text-muted-foreground">Version</dt>
            <dd className="min-w-0">
              {p.version ?? 'unknown'}{' '}
              {!p.versionVerified && (
                <span className="inline-flex items-center gap-1 text-warning">
                  <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Not verified (tested with {p.verifiedVersion})
                </span>
              )}
            </dd>
            <dt className="text-muted-foreground">Sign-in</dt>
            <dd className="flex min-w-0 flex-wrap items-center gap-2">
              <span className={`inline-flex items-center gap-1 ${auth.tone}`}>
                <AuthIcon aria-hidden="true" className="size-4 shrink-0" /> {auth.label}
              </span>
              {p.auth.account && <span className="min-w-0 break-all">{p.auth.account}</span>}
              {p.auth.plan && <span className="rounded-badge border border-border px-1 text-meta">{p.auth.plan}</span>}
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
                <dd className="min-w-0">{p.sandboxStatus}</dd>
              </>
            )}
            {p.quota && (
              <>
                <dt className="text-muted-foreground">Usage</dt>
                <dd className="min-w-0">
                  <QuotaMeter quota={p.quota} />
                </dd>
              </>
            )}
          </dl>
        )}

        {!isChecking && <ModelNotice text={p.modelNotice} />}

        {p.installed && p.auth.state !== 'loggedIn' && (
          <div className="flex flex-wrap items-center gap-2">
            <button type="button" className={primaryButton} disabled={busy !== null} onClick={() => void login()}>
              <LogIn aria-hidden="true" className="size-4" /> Sign in
            </button>
            <span className="min-w-0 text-muted-foreground">
              or run <code className="break-all rounded-md bg-muted px-1 font-mono text-code">{p.loginCommand}</code>
            </span>
          </div>
        )}

        {p.installed && <ProviderTest kind={p.kind} name={p.displayName} disabled={busy !== null} onTested={onReload} />}

        <form onSubmit={savePath} aria-label={`${p.displayName} executable`} className="flex flex-wrap items-end gap-2">
          <label className={`flex min-w-0 ${compact ? 'basis-44' : 'basis-56'} flex-1 flex-col gap-1 text-meta text-muted-foreground`}>
            Executable override (leave empty to auto-detect)
            <input className={`${input} w-full min-w-0`} value={path} placeholder={isMac ? '/path/to/tool' : 'C:\\path\\to\\tool.exe'} onChange={(e) => setPath(e.target.value)} />
          </label>
          <button type="submit" className={secondaryButton} disabled={busy !== null}>
            Save path
          </button>
        </form>

        {!compact && p.installed && p.kind === 'claudeCode' && <LongLivedSignIn provider={p} busy={busy !== null} run={run} onChange={onChange} />}

        {!compact && <Profiles provider={p} busy={busy !== null} run={run} onReload={onReload} />}

        {note && <p role="status">{note}</p>}
        {failure && (
          <p role="alert" className="text-danger">
            <InlineCodeText text={failure} />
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
  const visibleModels = filterVisibleModels(p.models, p.kind)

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
      <h3 className="text-ui font-semibold">Profiles</h3>
      <ul aria-label={`${p.displayName} profiles`} className="flex flex-col divide-y divide-border/60 rounded-card border border-border">
        {p.profiles.map((profile) => (
          <li key={profile.id} className="flex flex-wrap items-center gap-2 px-2 py-1.5">
            <span className="font-semibold">{profile.name}</span>
            <span className="rounded-badge border border-border px-1 text-meta">
              {profile.authMode === 'apiKey' ? (
                <span className="inline-flex items-center gap-1">
                  <KeyRound aria-hidden="true" className="size-3" /> API key
                </span>
              ) : (
                'Subscription'
              )}
            </span>
            {profile.isDefault && (
              <span className="inline-flex items-center gap-1 text-meta text-success">
                <Star aria-hidden="true" className="size-3" /> Default
              </span>
            )}
            <label className="ml-auto flex items-center gap-1 text-meta text-muted-foreground">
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
                {visibleModels.map((m) => (
                  <option key={m.id} value={m.id}>
                    {formatModelOptionLabel(m)}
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
          <label className="flex flex-col gap-1 text-meta text-muted-foreground">
            Name
            <input className={input} required maxLength={60} value={name} onChange={(e) => setName(e.target.value)} />
          </label>
          {canUseKey ? (
            <label className="flex flex-col gap-1 text-meta text-muted-foreground">
              API key (optional, stored in {secretStore})
              <input className={input} type="password" autoComplete="off" value={apiKey} onChange={(e) => setApiKey(e.target.value)} />
            </label>
          ) : (
            <p className="self-end text-meta text-muted-foreground">Codex profiles use KanbanShift's Codex sign-in.</p>
          )}
          <label className="flex flex-col gap-1 text-meta text-muted-foreground">
            Model
            <select className={input} value={model} onChange={(e) => setModel(e.target.value)}>
              <option value="">Provider default</option>
              {visibleModels.map((m) => (
                <option key={m.id} value={m.id}>
                  {formatModelOptionLabel(m)}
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

function AdditionalProviders({ compact }: { compact: boolean }) {
  const [checks, setChecks] = useState<AdditionalCliReadiness[]>([])
  const [loaded, setLoaded] = useState(false)
  const [checking, setChecking] = useState(false)
  const [failed, setFailed] = useState(false)

  const loadAdditional = useCallback(() => {
    listAdditionalProviders()
      .then((list) => {
        if (Array.isArray(list)) {
          setChecks(list)
        }
      })
      .catch(() => {
        // Optional probe cache: the user can choose Check again.
      })
      .finally(() => {
        setLoaded(true)
      })
  }, [])

  useEffect(() => {
    loadAdditional()
  }, [loadAdditional])

  useTabReturnRefresh(loadAdditional, true)

  const check = async () => {
    setChecking(true)
    setFailed(false)

    try {
      const next = await checkAdditionalProviders()
      setChecks(Array.isArray(next) ? next : [])
    } catch {
      setFailed(true)
    } finally {
      setChecking(false)
    }
  }

  const replace = (updated: AdditionalCliReadiness) => {
    setChecks((list) => list.map((entry) => (entry.kind === updated.kind ? updated : entry)))
  }

  return (
    <section
      aria-label="Additional CLI checks"
      className={`flex min-w-0 flex-col gap-3 rounded-card border border-border ${compact ? 'bg-card p-3' : 'bg-surface p-4'}`}
    >
      <div className="flex flex-wrap items-center gap-2">
        <h2 className="text-ui font-semibold">Gemini</h2>
        <button type="button" className={secondaryButton + ' ml-auto'} disabled={checking} onClick={() => void check()}>
          {checking ? (
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          ) : (
            <RefreshCw aria-hidden="true" className="size-4" />
          )}
          {checking ? 'Checking…' : 'Check again'}
        </button>
      </div>
      <p className="text-meta text-muted-foreground">
        KanbanShift uses Antigravity CLI (agy) with the Google sign-in of this computer. Without it, it uses Gemini CLI, which needs a sign-in of its own.
      </p>
      {failed && (
        <p role="alert" className="text-danger">
          Could not check Gemini.
        </p>
      )}
      {!loaded && !failed && checks.length === 0 && (
        <p role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin motion-reduce:animate-none" />
          <span>Checking…</span>
        </p>
      )}
      <div aria-live="polite" className="flex flex-col gap-3">
        {checks.map((entry) => (
          <AdditionalCliCard key={entry.kind ?? entry.name} entry={entry} compact={compact} onUpdated={replace} />
        ))}
      </div>
    </section>
  )
}

function AdditionalCliCard({
  entry,
  compact,
  onUpdated,
}: {
  entry: AdditionalCliReadiness
  compact: boolean
  onUpdated: (next: AdditionalCliReadiness) => void
}) {
  const [path, setPath] = useState(entry.pathOverridden ? (entry.executablePath ?? '') : '')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const caps = entry.capabilities
  const readyForWrite = Boolean(entry.readyForAsk && caps?.approvalRequests && entry.allowedModes.includes('write'))
  const writeReason = entry.writeBlockedReason ?? 'The CLI cannot request host approval before executing tools.'

  const savePath = async (e: FormEvent) => {
    e.preventDefault()
    setSaving(true)
    setError(null)

    try {
      onUpdated(await setAdditionalProviderPath(entry.kind, path))
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not update the executable path.'))
    } finally {
      setSaving(false)
    }
  }

  const verifiedBadges: string[] = []
  if (caps?.streaming) {
    verifiedBadges.push('Streaming')
  }
  if (caps?.readOnly) {
    verifiedBadges.push('Read-only')
  }
  if (caps?.approvalRequests) {
    verifiedBadges.push('Host approvals')
  }
  if (caps?.resume) {
    verifiedBadges.push('Resume')
  }
  if (caps?.strictMcp) {
    verifiedBadges.push('Exclusive MCP')
  }

  return (
    <article
      aria-label={entry.name}
      className={`flex min-w-0 flex-col gap-2 rounded-card border border-border ${compact ? 'bg-surface p-3' : 'bg-background p-3'}`}
    >
      <div className="flex flex-wrap items-center gap-2">
        <AgentIcon provider="geminiCli" name={entry.name} className="size-4" />
        <strong className="text-ui font-semibold">
          {entry.name}
          {entry.version ? ` ${entry.version}` : ''}
        </strong>
        {entry.installed && entry.verifiedVersion && !entry.versionVerified && (
          <span className="inline-flex items-center gap-1 text-meta text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5" /> Not verified (tested with {entry.verifiedVersion})
          </span>
        )}
      </div>

      {readyForWrite ? (
        <p className="flex items-center gap-1.5 text-meta text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Ready: Ask, Write &amp; workflow (ACP)</span>
        </p>
      ) : entry.readyForAsk ? (
        <p className="flex items-center gap-1.5 text-meta text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Ready: Ask (read-only)</span>
        </p>
      ) : (
        <p className="flex items-center gap-1.5 text-meta text-warning">
          <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Blocked: {entry.blockedReason ?? 'Verification required.'}</span>
        </p>
      )}

      {entry.readyForAsk && <ProviderTest kind={entry.kind} name={entry.name} disabled={saving} />}
      {entry.installed && !entry.readyForAsk && entry.blockedReason?.startsWith('Sign in') && <ProviderSignIn kind={entry.kind} />}

      {entry.readyForAsk && !readyForWrite && (
        <p className="flex items-center gap-1.5 text-meta text-warning">
          <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Write &amp; workflow steps — Blocked: {writeReason}</span>
        </p>
      )}

      {verifiedBadges.length > 0 && (
        <ul aria-label={`${entry.name} verified capabilities`} className="flex flex-wrap gap-1.5 text-meta">
          {verifiedBadges.map((cap) => (
            <li key={cap} className="rounded-badge border border-border bg-surface px-1.5 py-0.5 text-muted-foreground">
              {cap}
            </li>
          ))}
        </ul>
      )}

      {entry.installed && (
        <p className="text-meta text-muted-foreground">
          JSON events {entry.jsonEvents ? 'detected' : 'unknown'} · Read-only flag {entry.planMode ? 'detected' : 'unknown'}
          {Array.isArray(entry.models) && entry.models.length > 0
            ? ` · ${entry.models.length} model${entry.models.length === 1 ? '' : 's'} discovered`
            : entry.modelsUnavailableReason
              ? ` · ${entry.modelsUnavailableReason}`
              : ''}
        </p>
      )}

      {entry.installed && (
        <p className="text-meta text-muted-foreground">
          Thinking level is managed in Gemini CLI settings via{' '}
          <code className="rounded-md bg-muted px-1 font-mono text-code">modelConfigs.customOverrides</code> (
          <code className="rounded-md bg-muted px-1 font-mono text-code">thinkingLevel</code>).
        </p>
      )}

      {entry.kind && (
        <form onSubmit={(e) => void savePath(e)} aria-label={`${entry.name} executable`} className="flex flex-wrap items-end gap-2">
          <label className={`flex min-w-0 ${compact ? 'basis-44' : 'min-w-56'} flex-1 flex-col gap-1 text-meta text-muted-foreground`}>
            Executable override (leave empty to auto-detect)
            <input
              className={`${input} w-full min-w-0`}
              value={path}
              placeholder={isMac ? '/path/to/cli' : 'C:\\path\\to\\cli.exe'}
              onChange={(e) => setPath(e.target.value)}
            />
          </label>
          <button type="submit" className={secondaryButton} disabled={saving}>
            Save path
          </button>
        </form>
      )}

      {error && (
        <p role="alert" className="text-meta text-danger">
          <InlineCodeText text={error} />
        </p>
      )}
    </article>
  )
}
