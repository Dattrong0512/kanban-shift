import { useCallback, useEffect, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  Download,
  Loader2,
  Plug,
  Search,
  Unplug,
  XCircle,
} from 'lucide-react'
import { Disclosure } from '../../components'
import { apiErrorMessage, isReauthError } from '../../lib/api'
import {
  defaultJql,
  getJiraConnection,
  getProjectJiraSettings,
  importTickets,
  searchJira,
  type ImportResult,
  type JiraConnection,
  type JiraIssueSummary,
  type ProjectJiraSettings,
} from '../../lib/jira'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { BoardSourceCard } from './BoardSourceCard'
import { ImportSummary } from './ImportSummary'
import { ProjectJiraSettingsCard } from './ProjectJiraSettingsCard'

const JIRA_EVENTS = ['JiraConnectionChanged'] as const

const input = 'h-8 rounded-card border border-border bg-background px-2'
const primaryButton =
  'inline-flex h-8 items-center justify-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50'
const secondaryButton = 'inline-flex h-8 items-center justify-center gap-1.5 rounded-card border border-border px-3 font-semibold disabled:opacity-50'

export function useJiraConnection(rt: Realtime | null) {
  const [connection, setConnection] = useState<JiraConnection | null>(null)
  const [error, setError] = useState<string | null>(null)

  const reload = useCallback(() => {
    getJiraConnection()
      .then((c) => {
        setConnection(c)
        setError(null)
      })
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not read the Jira connection.')))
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
  focusBoardSourceToken?: number
  /** Opens Settings -> Jira, the one place where the Atlassian connection is managed. */
  onOpenJiraSettings?: () => void
}

/** Jira page: connection status, board source preview/import, advanced JQL search, and the project's requirement rules. */
/** The Atlassian connection is managed in Settings -> Jira only; this view shows its state and links there. */
function ConnectionStatus({ connection, onOpenSettings }: { connection: JiraConnection | null; onOpenSettings?: () => void }) {
  if (!connection) {
    return (
      <p className="flex items-center gap-2 text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Checking the Jira connection…
      </p>
    )
  }

  const connected = connection.status === 'connected'
  const needsReconnect = connection.status === 'reconnectRequired'
  const account = connection.accountEmail ? ` as ${connection.accountEmail}` : ''
  const text = connected
    ? `Connected to ${connection.siteUrl ?? 'Jira'}${account}`
    : needsReconnect
      ? `Reconnect required. ${connection.error ?? 'The Jira sign-in expired.'}`
      : connection.status === 'connecting'
        ? 'Waiting for you to sign in to Atlassian…'
        : 'Jira is not connected.'
  const action = connected ? 'Manage in Settings' : needsReconnect ? 'Reconnect in Settings' : 'Connect in Settings'

  return (
    <section
      aria-label="Atlassian connection"
      className={`flex flex-wrap items-center gap-2 rounded-card border px-3 py-2 text-[13px] ${
        needsReconnect ? 'border-warning/40 bg-warning/10' : 'border-border bg-surface'
      }`}
    >
      <span role={needsReconnect ? 'alert' : undefined} className="flex min-w-0 items-center gap-2">
        {connected ? (
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
        ) : needsReconnect ? (
          <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
        ) : (
          <Unplug aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        )}
        <span>{text}</span>
      </span>
      {onOpenSettings && (
        <button type="button" onClick={onOpenSettings} className={`${secondaryButton} ml-auto`}>
          <Plug aria-hidden="true" className="size-4" /> {action}
        </button>
      )}
    </section>
  )
}

export function JiraView({ project, realtime, importedKeys, onOpenTicket, focusBoardSourceToken = 0, onOpenJiraSettings }: Props) {
  const { connection, error, reload } = useJiraConnection(realtime)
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
        <ConnectionStatus connection={connection} onOpenSettings={onOpenJiraSettings} />
        {project && connection?.status === 'connected' && (
          <BoardSourceCard
            key={`board-source:${project.id}`}
            projectId={project.id}
            siteUrl={connection.siteUrl}
            defaultProjectKey={settings?.jiraProjectKey ?? null}
            importedKeys={importedKeys}
            onOpenTicket={onOpenTicket}
            onReauthRequired={reload}
            focusToken={focusBoardSourceToken}
          />
        )}
        {project && settings && connected && (
          <Disclosure title="Advanced: search with JQL">
            <SearchCard
              key={`search:${project.id}:${settings.jiraProjectKey ?? ''}`}
              projectId={project.id}
              projectKey={settings.jiraProjectKey}
              importedKeys={importedKeys}
              onOpenTicket={onOpenTicket}
              onReauthRequired={reload}
            />
          </Disclosure>
        )}
        {project && settings && connection?.status === 'connected' && (
          <ProjectJiraSettingsCard key={`settings:${project.id}`} projectId={project.id} settings={settings} onSaved={setSettings} onReauthRequired={reload} />
        )}
        {!project && <p className="text-muted-foreground">Add a project first: imported tickets belong to a project board.</p>}
      </div>
    </div>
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
      if (isReauthError(e)) {
        onReauthRequired()
      }

      setFailure(apiErrorMessage(e, 'The search failed.'))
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
      if (isReauthError(e)) {
        onReauthRequired()
      }

      setFailure(apiErrorMessage(e, 'The import failed.'))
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
    <section aria-label="Find and import issues" className="flex flex-col gap-3">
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
    </section>
  )
}
