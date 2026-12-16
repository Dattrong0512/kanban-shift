import { useEffect, useState, type FormEvent } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ExternalLink,
  KeyRound,
  Link2,
  Loader2,
  LogIn,
  RefreshCw,
  Save,
  Unplug,
  XCircle,
} from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../components'
import { ApiError } from '../../lib/api'
import {
  cancelJiraConnect,
  connectJiraApiToken,
  disconnectJira,
  getProjectJiraSettings,
  listIssueFields,
  saveProjectJiraSettings,
  selectJiraSite,
  startJiraOAuth,
  testJiraConnection,
  type AcSource,
  type JiraConnection,
  type JiraField,
  type ProjectJiraSettings,
} from '../../lib/jira'
import type { Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { useJiraConnection } from '../jira/JiraView'

function message(e: unknown, fallback: string) {
  return e instanceof ApiError ? e.message : fallback
}

interface Props {
  project: Project | null
  realtime: Realtime | null
}

/** Settings -> Jira: Atlassian Remote MCP connection and per-project Jira extraction rules. */
export function JiraSettings({ project, realtime }: Props) {
  const { connection, setConnection, error, reload } = useJiraConnection(realtime)
  const [settings, setSettings] = useState<ProjectJiraSettings | null>(null)
  const projectId = project?.id ?? null

  useEffect(() => {
    if (!projectId) {
      return undefined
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

  return (
    <div className="flex flex-col gap-5">
      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{error}</span>
        </p>
      )}
      <JiraConnectionCard connection={connection} onChange={setConnection} />
      {project && settings && connection?.status === 'connected' ? (
        <ProjectJiraCard key={project.id} projectId={project.id} projectName={project.name} settings={settings} onSaved={setSettings} onReauthRequired={reload} />
      ) : (
        <Card as="section" aria-label="Project Jira settings" padding="none">
          <CardHeader>
            <div className="flex flex-col gap-0.5">
              <CardTitle serif>Project Jira settings</CardTitle>
              <p className="text-[13px] text-muted-foreground">Configure default project key, acceptance criteria source, and requirement authors.</p>
            </div>
          </CardHeader>
          <div className="p-4 text-[14px] text-muted-foreground">
            {!project ? 'Select a project to configure project-specific Jira settings.' : 'Connect Atlassian above to configure project Jira settings.'}
          </div>
        </Card>
      )}
    </div>
  )
}

function JiraConnectionCard({ connection, onChange }: { connection: JiraConnection | null; onChange: (c: JiraConnection) => void }) {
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

  const needsReconnect = (connection?.status as string | undefined) === 'reconnectRequired'
  const showConnectOptions = connection !== null && (connection.status === 'disconnected' || connection.status === 'error' || needsReconnect)
  const preferApiToken = needsReconnect && connection?.authKind === 'apiToken'
  const authLabel = connection?.authKind === 'apiToken' ? 'API token' : 'Atlassian sign-in'

  return (
    <Card as="section" aria-label="Atlassian connection" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Atlassian connection</CardTitle>
          <p className="text-[13px] text-muted-foreground">Read Jira issues through the official Atlassian Remote MCP server with read-only scopes.</p>
        </div>
        {connection?.status === 'connected' && (
          <Chip tone="success" icon={CheckCircle2}>
            Connected
          </Chip>
        )}
        {needsReconnect && (
          <Chip tone="warning" icon={AlertTriangle}>
            Reconnect required
          </Chip>
        )}
      </CardHeader>

      <div className="flex flex-col gap-3 p-4">
        {!connection && (
          <p className="flex items-center gap-2 text-[14px] text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Checking the connection…</span>
          </p>
        )}

        {failure && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{failure}</span>
          </p>
        )}

        {connection?.status === 'connecting' && (
          <div className="flex flex-col gap-3">
            <p role="status" className="flex items-center gap-2 text-[14px] text-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none text-running" />
              <span>Waiting for you to sign in to Atlassian in the browser…</span>
            </p>
            <div className="flex flex-wrap gap-2">
              {connection.authorizeUrl && (
                <a
                  href={connection.authorizeUrl}
                  target="_blank"
                  rel="noreferrer noopener"
                  className="inline-flex h-9 items-center gap-2 rounded-pill border border-border bg-card px-4 text-[14px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted"
                >
                  <ExternalLink aria-hidden="true" className="size-4" />
                  Open sign-in page
                </a>
              )}
              <Button variant="secondary" onClick={() => void run('cancel', cancelJiraConnect)}>
                Cancel
              </Button>
            </div>
          </div>
        )}

        {showConnectOptions && connection && (
          <div className="flex flex-col gap-3">
            {needsReconnect && (
              <div role="alert" className="flex flex-col gap-1 rounded-card border border-warning/40 bg-warning/10 px-3.5 py-2.5 text-[13px]">
                <p className="flex flex-wrap items-center gap-1.5 font-semibold text-warning">
                  <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                  <span>Reconnect required</span>
                  <span className="font-normal text-muted-foreground">
                    {connection.accountEmail ? `as ${connection.accountEmail}` : ''} · {authLabel}
                  </span>
                </p>
                {connection.error && <p className="text-foreground">{connection.error}</p>}
              </div>
            )}

            {connection.status === 'error' && connection.error && (
              <p role="alert" className="flex items-center gap-1.5 text-[13px] text-warning">
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                <span>{connection.error}</span>
              </p>
            )}

            <p className="text-[13px] text-muted-foreground">Tokens stay in Windows Credential Manager; passwords never reach KanbanShift.</p>

            <div className="flex flex-wrap gap-2">
              {preferApiToken ? (
                <>
                  <Button variant="primary" aria-expanded={tokenForm} disabled={busy !== null} onClick={toggleTokenForm}>
                    <KeyRound aria-hidden="true" className="size-4" />
                    Reconnect with API token
                  </Button>
                  <Button variant="secondary" disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                    {busy === 'oauth' ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <LogIn aria-hidden="true" className="size-4" />}
                    Connect with Atlassian
                  </Button>
                </>
              ) : (
                <>
                  <Button variant="primary" disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                    {busy === 'oauth' ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <LogIn aria-hidden="true" className="size-4" />}
                    {needsReconnect ? 'Reconnect with Atlassian' : 'Connect with Atlassian'}
                  </Button>
                  <Button variant="secondary" aria-expanded={tokenForm} onClick={toggleTokenForm}>
                    <KeyRound aria-hidden="true" className="size-4" />
                    Use an API token
                  </Button>
                </>
              )}
              {needsReconnect && (
                <Button variant="secondary" disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
                  {busy === 'test' ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <RefreshCw aria-hidden="true" className="size-4" />}
                  Test connection
                </Button>
              )}
              {(connection.status === 'error' || needsReconnect) && (
                <Button variant="secondary" disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
                  <Unplug aria-hidden="true" className="size-4" />
                  Forget connection
                </Button>
              )}
            </div>

            {tokenForm && (
              <form onSubmit={submitToken} className="grid gap-3 sm:grid-cols-2" aria-label="API token sign-in">
                <Field label="Atlassian email" required>
                  <input className={FIELD_INPUT_CLASS} type="email" required autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
                </Field>
                <Field label="API token" required>
                  <input className={FIELD_INPUT_CLASS} type="password" required autoComplete="off" value={token} onChange={(e) => setToken(e.target.value)} />
                </Field>
                <Field label="Site (optional)" className="sm:col-span-2">
                  <input className={FIELD_INPUT_CLASS} placeholder="your-team.atlassian.net" value={site} onChange={(e) => setSite(e.target.value)} />
                </Field>
                <div>
                  <Button type="submit" variant="primary" disabled={busy !== null}>
                    {busy === 'token' ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Link2 aria-hidden="true" className="size-4" />}
                    Connect
                  </Button>
                </div>
              </form>
            )}
          </div>
        )}

        {connection?.status === 'connected' && (
          <div className="flex flex-col gap-3">
            <p role="status" className="flex flex-wrap items-center gap-1.5 text-[14px] text-foreground">
              <CheckCircle2 aria-hidden="true" className="size-4 text-success" />
              <span>Connected</span>
              <span className="text-muted-foreground">
                {connection.accountEmail ? `as ${connection.accountEmail}` : ''} · {authLabel}
              </span>
            </p>
            <Field label="Site" className="max-w-[420px]">
              <select className={FIELD_INPUT_CLASS} value={connection.cloudId ?? ''} onChange={(e) => void run('site', () => selectJiraSite(e.target.value))}>
                {!connection.cloudId && <option value="">Choose a site…</option>}
                {connection.sites.map((s) => (
                  <option key={s.cloudId} value={s.cloudId}>
                    {s.name} — {s.url}
                  </option>
                ))}
              </select>
            </Field>
            {!connection.cloudId && (
              <p className="flex items-center gap-1.5 text-[13px] text-warning">
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                <span>Choose which Atlassian site this install reads from.</span>
              </p>
            )}
            <div className="flex flex-wrap gap-2">
              <Button variant="secondary" disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
                {busy === 'test' ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <RefreshCw aria-hidden="true" className="size-4" />}
                Test connection
              </Button>
              <Button variant="secondary" disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
                <Unplug aria-hidden="true" className="size-4" />
                Disconnect
              </Button>
            </div>
          </div>
        )}
      </div>
    </Card>
  )
}

function ProjectJiraCard({
  projectId,
  projectName,
  settings,
  onSaved,
  onReauthRequired,
}: {
  projectId: string
  projectName: string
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
      const saved = await saveProjectJiraSettings(projectId, {
        jiraProjectKey: key.trim() || null,
        acSource: source,
        requirementAuthors: authors
          .split(',')
          .map((id) => id.trim())
          .filter(Boolean),
      })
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
    <Card as="section" aria-label="Project Jira settings" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Project Jira settings</CardTitle>
          <p className="text-[13px] text-muted-foreground">Configure Jira mapping and acceptance criteria rules for {projectName}.</p>
        </div>
      </CardHeader>
      <div className="p-4">
        <form onSubmit={(e) => void save(e)} className="flex flex-col gap-3.5" aria-label="Project Jira settings">
          <div className="grid gap-3 sm:grid-cols-[160px_1fr]">
            <Field label="Jira project key">
              <input className={`${FIELD_INPUT_CLASS} font-mono uppercase`} placeholder="PROJ" value={key} onChange={(e) => setKey(e.target.value)} />
            </Field>
            <Field label="Acceptance criteria come from">
              <select
                className={FIELD_INPUT_CLASS}
                value={source.kind}
                onChange={(e) => setSource({ kind: e.target.value as AcSource['kind'], headings: null, fieldId: null, fieldName: null })}
              >
                <option value="heading">A heading in the description</option>
                <option value="field">A Jira custom field</option>
                <option value="none">Nowhere (propose AC later)</option>
              </select>
            </Field>
          </div>

          <Field
            label="Requirement authors (Jira account IDs, comma separated)"
            hint="Comments from these accounts or starting with [REQ] update requirements on refresh."
          >
            <input className={FIELD_INPUT_CLASS} value={authors} onChange={(e) => setAuthors(e.target.value)} />
          </Field>

          {source.kind === 'heading' && (
            <Field label="Heading names (comma separated)">
              <input
                className={FIELD_INPUT_CLASS}
                value={(source.headings ?? []).join(', ')}
                placeholder="Acceptance Criteria, AC"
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
            </Field>
          )}

          {source.kind === 'field' && (
            <div className="flex flex-wrap items-end gap-2.5">
              <Field label="Sample issue" className="w-36">
                <input className={`${FIELD_INPUT_CLASS} font-mono uppercase`} placeholder="PROJ-1" value={sample} onChange={(e) => setSample(e.target.value)} />
              </Field>
              <Button variant="secondary" disabled={sample.trim().length === 0} onClick={() => void loadFields()}>
                Load fields
              </Button>
              <Field label="Field" className="min-w-[240px] flex-1">
                <select
                  className={FIELD_INPUT_CLASS}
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
              </Field>
            </div>
          )}

          {failure && (
            <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{failure}</span>
            </p>
          )}

          <div className="flex items-center gap-3">
            <Button type="submit" variant="primary" disabled={busy}>
              {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Save aria-hidden="true" className="size-4" />}
              Save settings
            </Button>
            {notice && (
              <span role="status" className="flex items-center gap-1.5 text-[13px] text-success">
                <CheckCircle2 aria-hidden="true" className="size-4" />
                <span>{notice}</span>
              </span>
            )}
          </div>
        </form>
      </div>
    </Card>
  )
}
