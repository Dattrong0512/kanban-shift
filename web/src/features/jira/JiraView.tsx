import { useCallback, useEffect, useState, type FormEvent } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  Download,
  ExternalLink,
  KeyRound,
  Link2,
  Loader2,
  LogIn,
  Plug,
  RefreshCw,
  Save,
  Search,
  Unplug,
  XCircle,
} from 'lucide-react'
import { ApiError } from '../../lib/api'
import {
  cancelJiraConnect,
  connectJiraApiToken,
  defaultJql,
  disconnectJira,
  getJiraConnection,
  getProjectJiraSettings,
  importTickets,
  listIssueFields,
  saveProjectJiraSettings,
  searchJira,
  selectJiraSite,
  startJiraOAuth,
  testJiraConnection,
  type AcSource,
  type ImportResult,
  type JiraConnection,
  type JiraField,
  type JiraIssueSummary,
  type ProjectJiraSettings,
} from '../../lib/jira'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'

const JIRA_EVENTS = ['JiraConnectionChanged'] as const

const input = 'h-8 rounded-card border border-border bg-background px-2'
const primaryButton =
  'inline-flex h-8 items-center justify-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50'
const secondaryButton = 'inline-flex h-8 items-center justify-center gap-1.5 rounded-card border border-border px-3 font-semibold disabled:opacity-50'

function message(e: unknown, fallback: string) {
  return e instanceof ApiError ? e.message : fallback
}

export function useJiraConnection(rt: Realtime | null) {
  const [connection, setConnection] = useState<JiraConnection | null>(null)
  const [error, setError] = useState<string | null>(null)

  const reload = useCallback(() => {
    getJiraConnection()
      .then((c) => {
        setConnection(c)
        setError(null)
      })
      .catch((e: unknown) => setError(message(e, 'Could not read the Jira connection.')))
  }, [])

  useEffect(() => {
    reload()
  }, [reload])

  useRealtimeEvents(rt, JIRA_EVENTS, null, reload)

  return { connection, setConnection, error, reload }
}

interface Props {
  project: Project | null
  realtime: Realtime | null
  importedKeys: ReadonlySet<string>
  onOpenTicket?: (ticketId: string) => void
}

/** Jira page: connection, per-project settings, JQL search and import (M3). */
export function JiraView({ project, realtime, importedKeys, onOpenTicket }: Props) {
  const { connection, setConnection, error, reload } = useJiraConnection(realtime)
  const [settings, setSettings] = useState<ProjectJiraSettings | null>(null)
  const projectId = project?.id ?? null

  useEffect(() => {
    if (!projectId) {
      return
    }

    let cancelled = false

    getProjectJiraSettings(projectId)
      .then((s) => {
        if (!cancelled) {
          setSettings(s)
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [projectId])

  const connected = connection?.status === 'connected' && !!connection.cloudId

  return (
    <div className="h-full overflow-y-auto">
      <div className="mx-auto flex max-w-[960px] flex-col gap-4 p-4">
        <h1 className="font-serif text-[24px] font-medium leading-tight">Jira tickets</h1>
        {error && (
          <p role="alert" className="text-danger">
            {error}
          </p>
        )}
        <ConnectionCard connection={connection} onChange={setConnection} />
        {project && settings && connection?.status === 'connected' && (
          <SettingsCard key={project.id} projectId={project.id} settings={settings} onSaved={setSettings} onReauthRequired={reload} />
        )}
        {project && settings && connected && (
          <SearchCard
            key={`${project.id}:${settings.jiraProjectKey ?? ''}`}
            projectId={project.id}
            projectKey={settings.jiraProjectKey}
            importedKeys={importedKeys}
            onOpenTicket={onOpenTicket}
            onReauthRequired={reload}
          />
        )}
        {!project && <p className="text-muted-foreground">Add a project first: imported tickets belong to a project board.</p>}
      </div>
    </div>
  )
}

function Card({ title, icon: Icon, children }: { title: string; icon: typeof Plug; children: React.ReactNode }) {
  return (
    <section aria-label={title} className="rounded-card border border-border bg-surface">
      <h2 className="flex items-center gap-2 border-b border-border px-3 py-2 text-[14px] font-semibold">
        <Icon aria-hidden="true" className="size-4" /> {title}
      </h2>
      <div className="flex flex-col gap-3 p-3">{children}</div>
    </section>
  )
}

function ConnectionCard({ connection, onChange }: { connection: JiraConnection | null; onChange: (c: JiraConnection) => void }) {
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [tokenForm, setTokenForm] = useState(false)
  const [email, setEmail] = useState('')
  const [token, setToken] = useState('')
  const [site, setSite] = useState('')

  const run = async (name: string, action: () => Promise<JiraConnection | void>) => {
    setBusy(name)
    setFailure(null)

    try {
      const next = await action()

      if (next) {
        onChange(next)
      }
    } catch (e) {
      setFailure(message(e, 'The Jira request failed.'))
    } finally {
      setBusy(null)
    }
  }

  const toggleTokenForm = () => {
    if (!tokenForm && connection) {
      if (!email && connection.accountEmail) {
        setEmail(connection.accountEmail)
      }

      if (!site && connection.siteUrl) {
        setSite(connection.siteUrl)
      }
    }

    setTokenForm(!tokenForm)
  }

  const submitToken = (e: FormEvent) => {
    e.preventDefault()
    void run('token', async () => {
      const next = await connectJiraApiToken(email, token, site.trim() || null)
      setToken('')
      setTokenForm(false)
      return next
    })
  }

  if (!connection) {
    return (
      <Card title="Atlassian connection" icon={Plug}>
        <p className="flex items-center gap-2 text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Checking the connection…
        </p>
      </Card>
    )
  }

  const needsReconnect = connection.status === 'reconnectRequired'
  const showConnectOptions = connection.status === 'disconnected' || connection.status === 'error' || needsReconnect
  const preferApiToken = needsReconnect && connection.authKind === 'apiToken'
  const authLabel = connection.authKind === 'apiToken' ? 'API token' : 'Atlassian sign-in'

  return (
    <Card title="Atlassian connection" icon={Plug}>
      {failure && (
        <p role="alert" className="flex items-center gap-1 text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" /> {failure}
        </p>
      )}

      {connection.status === 'connecting' && (
        <div className="flex flex-col gap-2">
          <p role="status" className="flex items-center gap-2">
            <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Waiting for you to sign in to Atlassian in the browser…
          </p>
          <div className="flex gap-2">
            {connection.authorizeUrl && (
              <a href={connection.authorizeUrl} target="_blank" rel="noreferrer noopener" className={secondaryButton}>
                <ExternalLink aria-hidden="true" className="size-4" /> Open sign-in page
              </a>
            )}
            <button type="button" className={secondaryButton} onClick={() => void run('cancel', cancelJiraConnect)}>
              Cancel
            </button>
          </div>
        </div>
      )}

      {showConnectOptions && (
        <div className="flex flex-col gap-3">
          {needsReconnect && (
            <div role="alert" className="flex flex-col gap-1 rounded-card border border-warning/40 bg-warning/10 px-3 py-2">
              <p className="flex flex-wrap items-center gap-1.5 font-semibold text-warning">
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0" /> Reconnect required
                <span className="font-normal text-muted-foreground">
                  {connection.accountEmail ? ` as ${connection.accountEmail}` : ''} · {authLabel}
                </span>
              </p>
              {connection.error && <p className="text-foreground">{connection.error}</p>}
            </div>
          )}
          {connection.status === 'error' && connection.error && (
            <p role="alert" className="flex items-center gap-1 text-warning">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0" /> {connection.error}
            </p>
          )}
          <p className="text-muted-foreground">
            KanbanShift reads Jira through the official Atlassian Remote MCP server with read-only scopes. Your password never reaches
            KanbanShift; tokens stay in Windows Credential Manager.
          </p>
          <div className="flex flex-wrap gap-2">
            {preferApiToken ? (
              <>
                <button type="button" className={primaryButton} aria-expanded={tokenForm} disabled={busy !== null} onClick={toggleTokenForm}>
                  <KeyRound aria-hidden="true" className="size-4" /> Reconnect with API token
                </button>
                <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                  {busy === 'oauth' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <LogIn aria-hidden="true" className="size-4" />}
                  Connect with Atlassian
                </button>
              </>
            ) : (
              <>
                <button type="button" className={primaryButton} disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                  {busy === 'oauth' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <LogIn aria-hidden="true" className="size-4" />}
                  {needsReconnect ? 'Reconnect with Atlassian' : 'Connect with Atlassian'}
                </button>
                <button type="button" className={secondaryButton} aria-expanded={tokenForm} onClick={toggleTokenForm}>
                  <KeyRound aria-hidden="true" className="size-4" /> Use an API token
                </button>
              </>
            )}
            {needsReconnect && (
              <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
                {busy === 'test' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <RefreshCw aria-hidden="true" className="size-4" />}
                Test connection
              </button>
            )}
            {(connection.status === 'error' || needsReconnect) && (
              <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
                <Unplug aria-hidden="true" className="size-4" /> Forget connection
              </button>
            )}
          </div>
          {tokenForm && (
            <form onSubmit={submitToken} className="grid gap-2 sm:grid-cols-[repeat(3,minmax(0,1fr))_auto]" aria-label="API token sign-in">
              <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
                Atlassian email
                <input className={input} type="email" required autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
              </label>
              <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
                API token
                <input className={input} type="password" required autoComplete="off" value={token} onChange={(e) => setToken(e.target.value)} />
              </label>
              <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
                Site (optional)
                <input className={input} placeholder="your-team.atlassian.net" value={site} onChange={(e) => setSite(e.target.value)} />
              </label>
              <button type="submit" className={`${primaryButton} self-end`} disabled={busy !== null}>
                {busy === 'token' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Link2 aria-hidden="true" className="size-4" />}
                Connect
              </button>
            </form>
          )}
        </div>
      )}

      {connection.status === 'connected' && (
        <div className="flex flex-col gap-3">
          <p role="status" className="flex flex-wrap items-center gap-1 text-success">
            <CheckCircle2 aria-hidden="true" className="size-4" /> Connected
            <span className="text-muted-foreground">
              {connection.accountEmail ? ` as ${connection.accountEmail}` : ''} · {connection.authKind === 'apiToken' ? 'API token' : 'Atlassian sign-in'}
            </span>
          </p>
          <label className="flex max-w-[420px] flex-col gap-1 text-[12px] text-muted-foreground">
            Site
            <select
              className={input}
              value={connection.cloudId ?? ''}
              onChange={(e) => void run('site', () => selectJiraSite(e.target.value))}
            >
              {!connection.cloudId && <option value="">Choose a site…</option>}
              {connection.sites.map((s) => (
                <option key={s.cloudId} value={s.cloudId}>
                  {s.name} — {s.url}
                </option>
              ))}
            </select>
          </label>
          {!connection.cloudId && <p className="text-warning">Choose which Atlassian site this install reads from.</p>}
          <div className="flex gap-2">
            <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
              {busy === 'test' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <RefreshCw aria-hidden="true" className="size-4" />}
              Test connection
            </button>
            <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
              <Unplug aria-hidden="true" className="size-4" /> Disconnect
            </button>
          </div>
        </div>
      )}
    </Card>
  )
}

function SettingsCard({
  projectId,
  settings,
  onSaved,
  onReauthRequired,
}: {
  projectId: string
  settings: ProjectJiraSettings
  onSaved: (s: ProjectJiraSettings) => void
  onReauthRequired: () => void
}) {
  const [key, setKey] = useState(settings.jiraProjectKey ?? '')
  const [authors, setAuthors] = useState(settings.requirementAuthors?.join(', ') ?? '')
  const [source, setSource] = useState<AcSource>(settings.acSource)
  const [sample, setSample] = useState('')
  const [fields, setFields] = useState<JiraField[] | null>(null)
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)

  const save = async (e: FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setFailure(null)
    setNotice(null)

    try {
      const saved = await saveProjectJiraSettings(projectId, { jiraProjectKey: key.trim() || null, acSource: source, requirementAuthors: authors.split(',').map((id) => id.trim()).filter(Boolean) })
      onSaved(saved)
      setKey(saved.jiraProjectKey ?? '')
      setSource(saved.acSource)
      setNotice('Saved.')
    } catch (err) {
      setFailure(message(err, 'Could not save the Jira settings.'))
    } finally {
      setBusy(false)
    }
  }

  const loadFields = async () => {
    setFailure(null)

    try {
      setFields(await listIssueFields(sample.trim().toUpperCase()))
    } catch (err) {
      if (err instanceof ApiError && err.code === 'reauth_required') {
        onReauthRequired()
      }

      setFailure(message(err, 'Could not read that issue.'))
    }
  }

  return (
    <Card title="Project settings" icon={Save}>
      <form onSubmit={(e) => void save(e)} className="flex flex-col gap-3" aria-label="Project Jira settings">
        <div className="flex flex-wrap gap-3">
          <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
            Jira project key
            <input className={`${input} w-32 font-mono uppercase`} placeholder="PROJ" value={key} onChange={(e) => setKey(e.target.value)} />
          </label>
          <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
            Acceptance criteria come from
            <select
              className={input}
              value={source.kind}
              onChange={(e) => setSource({ kind: e.target.value as AcSource['kind'], headings: null, fieldId: null, fieldName: null })}
            >
              <option value="heading">A heading in the description</option>
              <option value="field">A Jira custom field</option>
              <option value="none">Nowhere (propose AC later)</option>
            </select>
          </label>
        </div>

        <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
          Requirement authors (Jira account IDs, comma separated)
          <input className={input} value={authors} onChange={(e) => setAuthors(e.target.value)} />
          Comments from these accounts or starting with [REQ] update requirements on refresh. Acceptance criteria still come from the selected field or heading.
        </label>
        {source.kind === 'heading' && (
          <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
            Heading names (comma separated)
            <input
              className={input}
              value={(source.headings ?? []).join(', ')}
              placeholder="Acceptance Criteria, AC, Tiêu chí chấp nhận"
              onChange={(e) =>
                setSource({
                  ...source,
                  headings: e.target.value
                    .split(',')
                    .map((h) => h.trim())
                    .filter((h) => h.length > 0),
                })
              }
            />
          </label>
        )}

        {source.kind === 'field' && (
          <div className="flex flex-wrap items-end gap-2">
            <label className="flex flex-col gap-1 text-[12px] text-muted-foreground">
              Sample issue
              <input className={`${input} w-32 font-mono uppercase`} placeholder="PROJ-1" value={sample} onChange={(e) => setSample(e.target.value)} />
            </label>
            <button type="button" className={secondaryButton} disabled={sample.trim().length === 0} onClick={() => void loadFields()}>
              Load fields
            </button>
            <label className="flex min-w-[260px] flex-col gap-1 text-[12px] text-muted-foreground">
              Field
              <select
                className={input}
                value={source.fieldId ?? ''}
                onChange={(e) => {
                  const f = fields?.find((x) => x.id === e.target.value)
                  setSource({ kind: 'field', fieldId: e.target.value || null, fieldName: f?.name ?? null })
                }}
              >
                <option value="">{fields ? 'Choose a field…' : source.fieldName ? `${source.fieldName} (${source.fieldId})` : 'Load fields first'}</option>
                {source.fieldId && !fields && <option value={source.fieldId}>{source.fieldName ?? source.fieldId}</option>}
                {fields?.map((f) => (
                  <option key={f.id} value={f.id}>
                    {f.name} ({f.id}){f.hasValue ? '' : ' — empty on sample'}
                  </option>
                ))}
              </select>
            </label>
          </div>
        )}

        {failure && (
          <p role="alert" className="flex items-center gap-1 text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" /> {failure}
          </p>
        )}
        <div className="flex items-center gap-2">
          <button type="submit" className={primaryButton} disabled={busy}>
            {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Save aria-hidden="true" className="size-4" />}
            Save settings
          </button>
          {notice && (
            <span role="status" className="flex items-center gap-1 text-success">
              <CheckCircle2 aria-hidden="true" className="size-4" /> {notice}
            </span>
          )}
        </div>
      </form>
    </Card>
  )
}

function SearchCard({
  projectId,
  projectKey,
  importedKeys,
  onOpenTicket,
  onReauthRequired,
}: {
  projectId: string
  projectKey: string | null
  importedKeys: ReadonlySet<string>
  onOpenTicket?: (ticketId: string) => void
  onReauthRequired: () => void
}) {
  const [jql, setJql] = useState(() => defaultJql(projectKey))
  const [issues, setIssues] = useState<JiraIssueSummary[] | null>(null)
  const [next, setNext] = useState<string | null>(null)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [busy, setBusy] = useState<'search' | 'more' | 'import' | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [results, setResults] = useState<ImportResult[] | null>(null)

  const search = async (more: boolean) => {
    setBusy(more ? 'more' : 'search')
    setFailure(null)

    try {
      const page = await searchJira(jql, more ? next : null)
      setIssues(more ? [...(issues ?? []), ...page.issues] : page.issues)
      setNext(page.isLast ? null : page.nextPageToken)

      if (!more) {
        setSelected(new Set())
        setResults(null)
      }
    } catch (e) {
      if (e instanceof ApiError && e.code === 'reauth_required') {
        onReauthRequired()
      }

      setFailure(message(e, 'The search failed.'))
    } finally {
      setBusy(null)
    }
  }

  const runImport = async () => {
    setBusy('import')
    setFailure(null)

    try {
      const r = await importTickets(projectId, [...selected])
      setResults(r)
      setSelected(new Set())
    } catch (e) {
      if (e instanceof ApiError && e.code === 'reauth_required') {
        onReauthRequired()
      }

      setFailure(message(e, 'The import failed.'))
    } finally {
      setBusy(null)
    }
  }

  const toggle = (key: string) => {
    const s = new Set(selected)

    if (s.has(key)) {
      s.delete(key)
    } else {
      s.add(key)
    }

    setSelected(s)
  }

  return (
    <Card title="Find and import issues" icon={Search}>
      <form
        className="flex gap-2"
        aria-label="JQL search"
        onSubmit={(e) => {
          e.preventDefault()
          void search(false)
        }}
      >
        <label htmlFor="jql" className="sr-only">
          JQL
        </label>
        <input id="jql" className={`${input} min-w-0 flex-1 font-mono text-[12px]`} value={jql} onChange={(e) => setJql(e.target.value)} />
        <button type="submit" className={primaryButton} disabled={busy !== null || jql.trim().length === 0}>
          {busy === 'search' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Search aria-hidden="true" className="size-4" />}
          Search
        </button>
      </form>

      {failure && (
        <p role="alert" className="flex items-center gap-1 text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" /> {failure}
        </p>
      )}

      {results && <ImportSummary results={results} onOpenTicket={onOpenTicket} />}

      {issues && issues.length === 0 && <p className="text-muted-foreground">No issues match this query.</p>}
      {issues && issues.length > 0 && (
        <>
          <ul aria-label="Search results" className="flex flex-col divide-y divide-border/60 rounded-card border border-border">
            {issues.map((i) => {
              const imported = importedKeys.has(i.key)
              return (
                <li key={i.key}>
                  <label className="flex cursor-pointer items-start gap-2 px-2 py-1.5 hover:bg-muted/50">
                    <input
                      type="checkbox"
                      className="mt-1"
                      aria-label={`Select ${i.key}`}
                      checked={selected.has(i.key)}
                      onChange={() => toggle(i.key)}
                    />
                    <span className="flex min-w-0 flex-1 flex-col gap-0.5">
                      <span className="flex flex-wrap items-center gap-x-2 text-[12px] text-muted-foreground">
                        <span className="font-mono text-foreground">{i.key}</span>
                        {i.issueType && <span>{i.issueType}</span>}
                        {i.status && <span className="rounded-badge border border-border px-1">{i.status}</span>}
                        {imported && <span className="rounded-badge bg-muted px-1">on board</span>}
                      </span>
                      <span className="break-words">{i.summary}</span>
                    </span>
                  </label>
                </li>
              )
            })}
          </ul>
          <div className="flex items-center gap-2">
            <button type="button" className={primaryButton} disabled={busy !== null || selected.size === 0} onClick={() => void runImport()}>
              {busy === 'import' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Download aria-hidden="true" className="size-4" />}
              Import {selected.size > 0 ? selected.size : ''} to Backlog
            </button>
            {next && (
              <button type="button" className={secondaryButton} disabled={busy !== null} onClick={() => void search(true)}>
                {busy === 'more' && <Loader2 aria-hidden="true" className="size-4 animate-spin" />}
                Load more
              </button>
            )}
            <span className="ml-auto text-[12px] text-muted-foreground">{issues.length} shown</span>
          </div>
        </>
      )}
    </Card>
  )
}

const OUTCOME_TEXT: Record<ImportResult['outcome'], string> = {
  imported: 'Imported',
  updated: 'New version',
  unchanged: 'Up to date',
  failed: 'Failed',
}

function ImportSummary({ results, onOpenTicket }: { results: ImportResult[]; onOpenTicket?: (ticketId: string) => void }) {
  return (
    <ul aria-label="Import results" className="flex flex-col gap-1 rounded-card border border-border p-2">
      {results.map((r) => {
        const ok = r.outcome !== 'failed'
        const Icon = ok ? CheckCircle2 : XCircle
        return (
          <li key={r.issueKey} className="flex items-center gap-2 text-[13px]">
            <Icon aria-hidden="true" className={`size-4 shrink-0 ${ok ? 'text-success' : 'text-danger'}`} />
            <span className="font-mono text-[12px]">{r.issueKey}</span>
            <span>{OUTCOME_TEXT[r.outcome]}</span>
            {r.version !== null && <span className="text-muted-foreground">v{r.version}</span>}
            {r.error && <span className="text-muted-foreground">— {r.error}</span>}
            {r.ticketId && onOpenTicket && (
              <button type="button" className="ml-auto text-link underline" onClick={() => onOpenTicket(r.ticketId!)}>
                Open
              </button>
            )}
          </li>
        )
      })}
    </ul>
  )
}
