import { useCallback, useEffect, useState, type FormEvent } from 'react'
import {
  Archive,
  BookOpen,
  Check,
  CheckCircle2,
  CirclePause,
  FolderGit2,
  GitMerge,
  PencilLine,
  Plus,
  RefreshCw,
  Search,
  ShieldCheck,
  ShieldX,
  Trash2,
  XCircle,
} from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../components'
import { api, ApiError } from '../../lib/api'
import {
  addPermissionRule,
  listPermissionRules,
  removePermissionRule,
  type PermissionRuleDecision,
  type PermissionRuleKind,
  type PermissionRules,
} from '../../lib/permissions'
import type { Project } from '../../lib/types'
import {
  addVerification,
  approveVerification,
  detectVerification,
  listVerification,
  removeVerification,
  type VerificationCommand,
} from '../../lib/workflow'
import { EmbeddingSettings } from '../memory/EmbeddingSettings'

export type ProjectSubSection = 'verification' | 'permissions' | 'memory' | 'automation'

interface Props {
  project: Project | null
  section: ProjectSubSection
  onAddProject?: () => void
}

/** Settings -> Project: Verification, Permissions, Memory, and Automation for the active project. */
export function ProjectSettings({ project, section, onAddProject }: Props) {
  if (!project) {
    return (
      <Card as="section" aria-label="No project selected" padding="md">
        <div className="flex flex-col items-start gap-3 py-2">
          <h2 className="font-serif text-[24px] font-medium leading-tight text-foreground">No project selected</h2>
          <p className="text-[14px] text-muted-foreground">
            Add or select a local Git repository to configure verification, permissions, memory, and automation.
          </p>
          {onAddProject && (
            <Button variant="primary" onClick={onAddProject}>
              <Plus aria-hidden="true" className="size-4" />
              Add project
            </Button>
          )}
        </div>
      </Card>
    )
  }

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
        <span>Active project</span>
        <Chip icon={FolderGit2}>{project.name}</Chip>
      </div>

      {section === 'verification' && <VerificationCard key={project.id} projectId={project.id} />}
      {section === 'permissions' && <PermissionsCard key={project.id} projectId={project.id} />}
      {section === 'memory' && <MemoryCard key={project.id} projectId={project.id} />}
      {section === 'automation' && <AutomationCard key={project.id} projectId={project.id} />}
    </div>
  )
}

function VerificationCard({ projectId }: { projectId: string }) {
  const [commands, setCommands] = useState<VerificationCommand[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [name, setName] = useState('')
  const [command, setCommand] = useState('')
  const [cwd, setCwd] = useState('')
  const [timeout, setTimeoutSeconds] = useState('600')
  const [required, setRequired] = useState(true)

  const load = useCallback(() => {
    listVerification(projectId)
      .then((r) => setCommands(r.commands))
      .catch((e: unknown) => setError(e instanceof ApiError ? e.message : 'Could not load the verification commands.'))
  }, [projectId])

  useEffect(() => {
    load()
  }, [load])

  const act = async (action: () => Promise<unknown>) => {
    setBusy(true)
    setError(null)

    try {
      await action()
      load()
      return true
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'The action failed.')
      return false
    } finally {
      setBusy(false)
    }
  }

  const add = async (e: FormEvent) => {
    e.preventDefault()
    const ok = await act(() =>
      addVerification(projectId, {
        name: name.trim(),
        command: command.trim(),
        cwd: cwd.trim() || undefined,
        timeoutSeconds: Number(timeout) || 600,
        required,
      }),
    )

    if (ok) {
      setName('')
      setCommand('')
      setCwd('')
    }
  }

  return (
    <Card as="section" aria-label="Verification" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Verification</CardTitle>
          <p className="text-[13px] text-muted-foreground">Approve commands KanbanShift runs in ticket workspaces before code review.</p>
        </div>
        <Button variant="secondary" disabled={busy} onClick={() => void act(() => detectVerification(projectId))}>
          <Search aria-hidden="true" className="size-4" />
          Detect from repository
        </Button>
      </CardHeader>

      <div className="@container flex flex-col gap-4 p-4">
        {commands && commands.length === 0 && <p className="text-[14px] text-muted-foreground">No commands yet. Detect from the repository or add one below.</p>}
        {commands && commands.length > 0 && (
          <ul aria-label="Verification commands" className="flex flex-col gap-2">
            {commands.map((c) => (
              <li key={c.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[13px]">
                {c.status === 'approved' ? (
                  <Chip tone="success" icon={CheckCircle2}>
                    Approved
                  </Chip>
                ) : (
                  <Chip tone="warning" icon={Search}>
                    Suggested
                  </Chip>
                )}
                <span className="font-semibold text-foreground">{c.name}</span>
                <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-muted-foreground" title={c.command}>
                  {c.cwd ? `${c.cwd}> ` : ''}
                  {c.command}
                </span>
                {!c.required && <span className="text-[12px] text-muted-foreground">optional</span>}
                {c.status === 'proposed' && (
                  <Button variant="secondary" disabled={busy} onClick={() => void act(() => approveVerification(c.id))}>
                    <Check aria-hidden="true" className="size-4" />
                    Approve
                  </Button>
                )}
                <Button
                  variant="icon"
                  disabled={busy}
                  onClick={() => void act(() => removeVerification(c.id))}
                  aria-label={`Remove ${c.name}`}
                  title="Remove"
                  className="hover:text-danger"
                >
                  <Trash2 aria-hidden="true" className="size-4" />
                </Button>
              </li>
            ))}
          </ul>
        )}

        <form onSubmit={add} aria-label="Add verification command" className="grid gap-3 rounded-card border border-border bg-surface p-3.5 @[480px]:grid-cols-2">
          <Field id="settings-verify-name" label="Name" className="min-w-0">
            <input value={name} onChange={(e) => setName(e.target.value)} className={FIELD_INPUT_CLASS} />
          </Field>
          <Field id="settings-verify-command" label="Command" className="min-w-0">
            <input value={command} onChange={(e) => setCommand(e.target.value)} placeholder="npm test" className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`} />
          </Field>
          <Field id="settings-verify-cwd" label="Folder" className="min-w-0">
            <input value={cwd} onChange={(e) => setCwd(e.target.value)} placeholder="workspace root" className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`} />
          </Field>
          <Field id="settings-verify-timeout" label="Timeout (s)" className="min-w-0">
            <input
              type="number"
              min={5}
              max={7200}
              value={timeout}
              onChange={(e) => setTimeoutSeconds(e.target.value)}
              className={FIELD_INPUT_CLASS}
            />
          </Field>
          <label className="flex items-center gap-2 text-[13px] text-foreground @[480px]:col-span-2">
            <input type="checkbox" checked={required} onChange={(e) => setRequired(e.target.checked)} />
            <span>Required (a failure sends the ticket back to Implement)</span>
          </label>
          <div className="@[480px]:col-span-2">
            <Button type="submit" variant="primary" disabled={busy || !name.trim() || !command.trim()}>
              <Plus aria-hidden="true" className="size-4" />
              Add command
            </Button>
          </div>
        </form>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}
      </div>
    </Card>
  )
}

function PermissionsCard({ projectId }: { projectId: string }) {
  const [data, setData] = useState<PermissionRules | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [kind, setKind] = useState<PermissionRuleKind>('command')
  const [pattern, setPattern] = useState('')
  const [decision, setDecision] = useState<PermissionRuleDecision>('allow')

  const load = useCallback(() => {
    listPermissionRules(projectId)
      .then((r) =>
        setData({
          rules: Array.isArray(r?.rules) ? r.rules : [],
          builtIn: {
            alwaysDenied: Array.isArray(r?.builtIn?.alwaysDenied) ? r.builtIn.alwaysDenied : [],
            alwaysAllowed: Array.isArray(r?.builtIn?.alwaysAllowed) ? r.builtIn.alwaysAllowed : [],
          },
        }),
      )
      .catch((e: unknown) => setError(e instanceof ApiError ? e.message : 'Could not load the permission rules.'))
  }, [projectId])

  useEffect(() => {
    load()
  }, [load])

  const act = async (action: () => Promise<unknown>) => {
    setBusy(true)
    setError(null)

    try {
      await action()
      load()
      return true
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'The action failed.')
      return false
    } finally {
      setBusy(false)
    }
  }

  const add = async (e: FormEvent) => {
    e.preventDefault()

    if (await act(() => addPermissionRule(projectId, { kind, pattern: pattern.trim(), decision }))) {
      setPattern('')
    }
  }

  return (
    <Card as="section" aria-label="Permissions" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Permissions</CardTitle>
          <p className="text-[13px] text-muted-foreground">Control which tools and commands agents can run without asking in chat.</p>
        </div>
      </CardHeader>

      <div className="@container flex flex-col gap-4 p-4">
        {data && (
          <div className="grid gap-3 @[480px]:grid-cols-2">
            <section aria-label="Always denied" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
              <h3 className="flex items-center gap-1.5 text-[13px] font-semibold text-danger">
                <ShieldX aria-hidden="true" className="size-4 shrink-0" />
                <span>Always denied</span>
              </h3>
              <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                {data.builtIn.alwaysDenied.map((t) => (
                  <li key={t}>{t}</li>
                ))}
              </ul>
            </section>
            <section aria-label="Allowed without asking" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
              <h3 className="flex items-center gap-1.5 text-[13px] font-semibold text-success">
                <ShieldCheck aria-hidden="true" className="size-4 shrink-0" />
                <span>Allowed without asking</span>
              </h3>
              <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                {data.builtIn.alwaysAllowed.map((t) => (
                  <li key={t}>{t}</li>
                ))}
              </ul>
            </section>
          </div>
        )}

        <p className="text-[13px] text-muted-foreground">Anything else asks you in chat. Custom rules apply first and deny wins.</p>

        {data && data.rules.length === 0 && <p className="text-[14px] text-muted-foreground">No custom rules yet.</p>}
        {data && data.rules.length > 0 && (
          <ul aria-label="Permission rules" className="flex flex-col gap-2">
            {data.rules.map((r) => (
              <li key={r.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[13px]">
                {r.decision === 'allow' ? (
                  <Chip tone="success" icon={ShieldCheck}>
                    Allow
                  </Chip>
                ) : (
                  <Chip tone="danger" icon={ShieldX}>
                    Deny
                  </Chip>
                )}
                <span className="text-muted-foreground">{r.kind === 'command' ? 'command' : 'tool'}</span>
                <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground" title={r.pattern}>
                  {r.pattern}
                </span>
                <span className="text-[12px] text-muted-foreground">{r.ticketId ? 'this ticket only' : 'project'}</span>
                <Button
                  variant="icon"
                  disabled={busy}
                  onClick={() => void act(() => removePermissionRule(projectId, r.id))}
                  aria-label={`Remove rule ${r.pattern}`}
                  title="Remove"
                  className="hover:text-danger"
                >
                  <Trash2 aria-hidden="true" className="size-4" />
                </Button>
              </li>
            ))}
          </ul>
        )}

        <form onSubmit={add} aria-label="Add permission rule" className="flex flex-wrap items-end gap-2.5 rounded-card border border-border bg-surface p-3.5">
          <Field id="settings-rule-decision" label="Decision" className="w-28">
            <select value={decision} onChange={(e) => setDecision(e.target.value as PermissionRuleDecision)} className={FIELD_INPUT_CLASS}>
              <option value="allow">Allow</option>
              <option value="deny">Deny</option>
            </select>
          </Field>
          <Field id="settings-rule-kind" label="Kind" className="w-32">
            <select value={kind} onChange={(e) => setKind(e.target.value as PermissionRuleKind)} className={FIELD_INPUT_CLASS}>
              <option value="command">Command</option>
              <option value="tool">Tool</option>
            </select>
          </Field>
          <Field
            id="settings-rule-pattern"
            label="Pattern"
            hint="A trailing * matches any command starting with the prefix."
            className="min-w-0 basis-48 flex-1"
          >
            <input
              value={pattern}
              onChange={(e) => setPattern(e.target.value)}
              placeholder={kind === 'command' ? 'npm install *' : 'WebFetch'}
              className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
            />
          </Field>
          <Button type="submit" variant="primary" disabled={busy || !pattern.trim()}>
            <Plus aria-hidden="true" className="size-4" />
            Add rule
          </Button>
        </form>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}
      </div>
    </Card>
  )
}

interface MemoryEntry {
  id: string
  kind: string
  state: 'candidate' | 'verified' | 'archived'
  revision: number
  body: string
  sources: string
}

interface MemorySource {
  ticketId: string
  version: number
  runId: string
  evidence: string
  files: string[]
}

function MemoryCard({ projectId }: { projectId: string }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/memory`
  const [entries, setEntries] = useState<MemoryEntry[]>([])
  const [query, setQuery] = useState('')
  const [draft, setDraft] = useState('')
  const [editing, setEditing] = useState<MemoryEntry | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [related, setRelated] = useState<{ key: string; matches: MemoryEntry[] } | null>(null)
  const [version, setVersion] = useState(0)

  const refresh = useCallback(() => setVersion((v) => v + 1), [])

  useEffect(() => {
    const controller = new AbortController()
    const timer = setTimeout(() => {
      api<MemoryEntry[]>(path + '?q=' + encodeURIComponent(query), { signal: controller.signal })
        .then(setEntries)
        .catch(() => {
          if (!controller.signal.aborted) {
            setError('Could not load project memory.')
          }
        })
    }, 150)

    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [path, query, version])

  const findRelated = async (entry: MemoryEntry) => {
    setBusy(true)
    setError('')
    setRelated(null)

    try {
      const matches = await api<MemoryEntry[]>(path + '/' + entry.id + '/related?revision=' + entry.revision)
      setRelated({ key: entry.id + '/' + entry.revision, matches })
    } catch {
      setError('Could not find related entries.')
    } finally {
      setBusy(false)
    }
  }

  const change = async (action: string, entry?: MemoryEntry | null, target?: MemoryEntry) => {
    setBusy(true)
    setError('')

    try {
      setRelated(null)
      await api(path, {
        method: 'POST',
        body: {
          action,
          id: entry?.id,
          revision: entry?.revision ?? 0,
          body: draft.trim(),
          targetId: target?.id,
          targetRevision: target?.revision,
        },
      })

      if (action === 'add' || action === 'edit') {
        setEditing(null)
        setDraft('')
        setQuery('')
      }

      refresh()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not update memory.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Card as="section" aria-label="Memory" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Memory</CardTitle>
          <p className="text-[13px] text-muted-foreground">Only verified entries appear in workflow briefs; edits require verification again.</p>
        </div>
        <Button variant="secondary" onClick={refresh}>
          <RefreshCw aria-hidden="true" className="size-4" />
          Refresh
        </Button>
      </CardHeader>

      <div className="@container flex flex-col gap-4 p-4">
        <EmbeddingSettings path={path} refresh={refresh} />

        <div className="flex items-center gap-2">
          <Search aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <input
            aria-label="Search memory"
            className={`${FIELD_INPUT_CLASS} flex-1`}
            placeholder="Search project knowledge…"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
        </div>

        <div className="flex flex-col gap-2">
          <textarea
            aria-label="Memory text"
            className="min-h-[84px] w-full rounded-input border border-input bg-card p-3 text-[14px] text-foreground placeholder:text-muted-foreground"
            rows={3}
            maxLength={2000}
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            placeholder="Record a reusable project fact…"
          />
          <div className="flex flex-wrap gap-2">
            <Button variant="primary" disabled={busy || !draft.trim()} onClick={() => void change(editing ? 'edit' : 'add', editing)}>
              {editing ? 'Save as candidate' : 'Add candidate'}
            </Button>
            {editing && (
              <Button
                variant="secondary"
                onClick={() => {
                  setEditing(null)
                  setDraft('')
                }}
              >
                Cancel
              </Button>
            )}
          </div>
        </div>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}

        {entries.length === 0 && <p className="text-[14px] text-muted-foreground">No matching entries.</p>}

        {entries.map((entry) => {
          const sources = JSON.parse(entry.sources) as MemorySource[]

          return (
            <article key={entry.id} className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-3.5 text-[13px]">
              <div className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
                {entry.state === 'verified' ? (
                  <CheckCircle2 aria-hidden="true" className="size-3.5 text-success" />
                ) : entry.state === 'archived' ? (
                  <Archive aria-hidden="true" className="size-3.5" />
                ) : (
                  <BookOpen aria-hidden="true" className="size-3.5" />
                )}
                <span>
                  {entry.state} · {entry.kind} · v{entry.revision}
                </span>
              </div>
              <p className="whitespace-pre-wrap break-words text-[14px] text-foreground">{entry.body}</p>
              {sources.length > 0 && (
                <details>
                  <summary className="cursor-pointer text-link">Evidence ({sources.length})</summary>
                  {sources.map((s) => (
                    <p className="mt-1 break-words text-[12px] text-muted-foreground" key={s.runId}>
                      {s.ticketId} v{s.version} · {s.evidence} {s.files.join(', ')}
                    </p>
                  ))}
                </details>
              )}
              <fieldset disabled={busy} className="flex flex-wrap items-center gap-2">
                {entry.state !== 'verified' && (
                  <Button variant="secondary" onClick={() => void change('verify', entry)}>
                    <CheckCircle2 aria-hidden="true" className="size-4 text-success" />
                    Verify
                  </Button>
                )}
                <Button
                  variant="secondary"
                  onClick={() => {
                    setEditing(entry)
                    setDraft(entry.body)
                  }}
                >
                  <PencilLine aria-hidden="true" className="size-4" />
                  Edit
                </Button>
                {entry.state !== 'archived' && (
                  <Button variant="secondary" onClick={() => void change('archive', entry)}>
                    <Archive aria-hidden="true" className="size-4" />
                    Archive
                  </Button>
                )}
                {entry.state === 'verified' && (
                  <Button variant="secondary" onClick={() => void findRelated(entry)}>
                    <Search aria-hidden="true" className="size-4" />
                    Find similar
                  </Button>
                )}
                <label className="inline-flex h-9 items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[13px] font-medium text-foreground shadow-card focus-within:outline-2 focus-within:outline-offset-2 focus-within:outline-ring">
                  <GitMerge aria-hidden="true" className="size-4 text-muted-foreground" />
                  <select
                    aria-label="Merge into"
                    className="max-w-44 border-0 bg-transparent text-[13px] text-foreground outline-none"
                    value=""
                    onChange={(e) => {
                      const target = entries.find((m) => m.id === e.target.value)

                      if (target && window.confirm('Archive this entry and transfer its sources to “' + target.body + '”?')) {
                        void change('merge', entry, target)
                      }
                    }}
                  >
                    <option value="">Merge into…</option>
                    {entries
                      .filter((m) => m.id !== entry.id && m.state !== 'archived')
                      .map((m) => (
                        <option key={m.id} value={m.id}>
                          {m.body.slice(0, 80)}
                        </option>
                      ))}
                  </select>
                </label>
              </fieldset>
              {related?.key === entry.id + '/' + entry.revision && (
                <div className="rounded-card border border-border bg-muted p-3">
                  <p role="status" className="text-[13px] text-foreground">
                    {related.matches.length ? 'Similar verified entries' : 'No suggestions. Check embedding settings or verify more entries.'}
                  </p>
                  {related.matches.map((target) => (
                    <div className="mt-2 flex items-center justify-between gap-2" key={target.id}>
                      <p className="break-words text-[13px]">{target.body}</p>
                      <Button
                        variant="secondary"
                        disabled={busy}
                        onClick={() => {
                          if (window.confirm('Archive this entry and transfer its sources to “' + target.body + '”?')) {
                            void change('merge', entry, target)
                          }
                        }}
                      >
                        <GitMerge aria-hidden="true" className="size-4" />
                        Merge into this
                      </Button>
                    </div>
                  ))}
                </div>
              )}
            </article>
          )
        })}
      </div>
    </Card>
  )
}

const INITIAL_AUTOMATION = {
  sourceHash: null as string | null,
  kind: 'skill',
  name: '',
  body: '',
  event: 'BeforeStepStart',
  step: '*',
  provider: '*',
  order: 10,
  timeout: 60,
  blocking: false,
  global: false,
  repoRoot: false,
}

interface AutomationEntry {
  id: string
  version: number
  hash: string
  enabled: boolean
  trusted: boolean
  rule: typeof INITIAL_AUTOMATION
}

interface AutomationOverview {
  events: string[]
  suggestions: (typeof INITIAL_AUTOMATION)[]
  rules: AutomationEntry[]
  runs: { name: string; event: string; status: string; output: string; at: number }[]
}

function AutomationCard({ projectId }: { projectId: string }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/automation`
  const [data, setData] = useState<AutomationOverview | null>(null)
  const [draft, setDraft] = useState(INITIAL_AUTOMATION)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    api<AutomationOverview>(path)
      .then(setData)
      .catch(() => setError('Cannot load automation.'))
  }, [path])

  const run = async (entry?: AutomationEntry, action?: string) => {
    setBusy(true)
    setError('')

    try {
      if (entry) {
        if (action === 'delete' && !window.confirm('Remove ' + entry.rule.name + '?')) {
          return
        }

        await api(path + '/' + entry.id, { method: 'POST', body: { action, hash: entry.hash, version: entry.version } })
      } else if (action === 'save') {
        await api(path, { method: 'PUT', body: draft })
        setDraft(INITIAL_AUTOMATION)
      }

      setData(await api<AutomationOverview>(path))
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not update automation.')
    } finally {
      setBusy(false)
    }
  }

  const update = (change: Partial<typeof INITIAL_AUTOMATION>) => setDraft({ ...draft, ...change })

  return (
    <Card as="section" aria-label="Automation" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Automation</CardTitle>
          <p className="text-[13px] text-muted-foreground">Review each saved skill, hook, or read-only MCP tool before enabling it.</p>
        </div>
        <Button variant="secondary" disabled={busy} onClick={() => void run()}>
          <RefreshCw aria-hidden="true" className="size-4" />
          Refresh
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-4 p-4 text-[13px]">
        {!!data?.suggestions.length && (
          <details className="rounded-card border border-border bg-surface p-3">
            <summary className="cursor-pointer font-semibold text-muted-foreground">
              Repository suggests {data.suggestions.length} hooks · Review
            </summary>
            <div className="mt-2 flex flex-wrap gap-2">
              {data.suggestions.map((rule) => (
                <Button key={rule.name} variant="secondary" onClick={() => setDraft(rule)}>
                  Review {rule.name}
                </Button>
              ))}
            </div>
          </details>
        )}

        {draft.sourceHash && (
          <p role="status" className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-muted px-3 py-2 text-[13px]">
            <span>Repository suggestion from .kanbanshift/hooks.json. Saving replaces the project hook of the same name and disables it until reviewed.</span>
            <Button variant="secondary" onClick={() => setDraft(INITIAL_AUTOMATION)}>
              Cancel
            </Button>
          </p>
        )}

        <fieldset disabled={busy} className="flex min-w-0 flex-col gap-3 rounded-card border border-border bg-surface p-3.5">
          <fieldset className="flex min-w-0 flex-col gap-3" disabled={!!draft.sourceHash}>
            <div className="flex flex-wrap items-center gap-2.5">
              <select
                aria-label="Entry type"
                value={draft.kind}
                className={`${FIELD_INPUT_CLASS} w-44 max-w-full`}
                onChange={(e) => setDraft({ ...INITIAL_AUTOMATION, kind: e.target.value })}
              >
                <option value="skill">Skill</option>
                <option value="hook">Hook</option>
                <option value="mcp">MCP read tool</option>
              </select>
              <input
                aria-label="Name"
                value={draft.name}
                className={`${FIELD_INPUT_CLASS} min-w-0 basis-44 flex-1`}
                placeholder={draft.kind === 'mcp' ? 'Exact tool name' : 'Name'}
                onChange={(e) => update({ name: e.target.value })}
              />
              {draft.kind !== 'mcp' && (
                <label className="inline-flex items-center gap-1.5 text-[13px] text-foreground">
                  <input type="checkbox" checked={draft.global} onChange={(e) => update({ global: e.target.checked })} />
                  <span>All projects</span>
                </label>
              )}
            </div>

            {draft.kind !== 'mcp' && (
              <div className="flex flex-wrap gap-2.5">
                <select
                  aria-label="Workflow step"
                  className={`${FIELD_INPUT_CLASS} w-44 max-w-full`}
                  value={draft.step}
                  onChange={(e) => update({ step: e.target.value })}
                >
                  <option value="*">All steps</option>
                  {['backlog', 'explain', 'plan', 'planReview', 'implement', 'testing', 'codeReview', 'done'].map((s) => (
                    <option key={s}>{s}</option>
                  ))}
                </select>
                {draft.kind === 'skill' && (
                  <select
                    aria-label="Provider"
                    className={`${FIELD_INPUT_CLASS} w-44 max-w-full`}
                    value={draft.provider}
                    onChange={(e) => update({ provider: e.target.value })}
                  >
                    <option value="*">All agents</option>
                    <option value="claudeCode">Claude Code</option>
                    <option value="codex">Codex</option>
                  </select>
                )}
              </div>
            )}

            {draft.kind === 'hook' && (
              <>
                <div className="flex flex-wrap items-center gap-2.5">
                  <select
                    aria-label="Hook event"
                    value={draft.event}
                    className={`${FIELD_INPUT_CLASS} w-52`}
                    onChange={(e) => update({ event: e.target.value, blocking: false })}
                  >
                    {data?.events.map((name) => (
                      <option key={name}>{name}</option>
                    ))}
                  </select>
                  <label className="inline-flex items-center gap-1.5">
                    <span>Order</span>
                    <input
                      className={`${FIELD_INPUT_CLASS} w-20`}
                      type="number"
                      value={draft.order}
                      onChange={(e) => update({ order: Number(e.target.value) })}
                    />
                  </label>
                  <label className="inline-flex items-center gap-1.5">
                    <span>Timeout (s)</span>
                    <input
                      className={`${FIELD_INPUT_CLASS} w-20`}
                      type="number"
                      value={draft.timeout}
                      onChange={(e) => update({ timeout: Number(e.target.value) })}
                    />
                  </label>
                  <label className="inline-flex items-center gap-1.5">
                    <input type="checkbox" checked={draft.repoRoot} onChange={(e) => update({ repoRoot: e.target.checked })} />
                    <span>Repository root</span>
                  </label>
                  {draft.event.startsWith('Before') && (
                    <label className="inline-flex items-center gap-1.5">
                      <input type="checkbox" checked={draft.blocking} onChange={(e) => update({ blocking: e.target.checked })} />
                      <span>Block on failure</span>
                    </label>
                  )}
                </div>
                <p className="text-[13px] text-muted-foreground">
                  Single command only: echo, dir, ver, Git status/diff/log/rev-parse, and dotnet build/test/format.
                </p>
              </>
            )}

            {draft.kind === 'skill' && (
              <label className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
                <span>Import SKILL.md</span>
                <input
                  type="file"
                  accept=".md"
                  className="max-w-full text-[13px]"
                  onChange={async (e) => {
                    const file = e.target.files?.[0]

                    if (file && file.size <= 64000) {
                      update({ body: await file.text() })
                    }
                  }}
                />
              </label>
            )}

            {draft.kind === 'mcp' && (
              <p className="text-[13px] text-muted-foreground">
                Use an HTTPS or loopback URL without credentials; only explicitly read-only tools are accepted.
              </p>
            )}

            <textarea
              className="w-full rounded-input border border-input bg-card p-3 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground"
              rows={draft.kind === 'skill' ? 6 : 2}
              aria-label="Definition"
              placeholder={draft.kind === 'skill' ? 'Skill Markdown' : draft.kind === 'hook' ? 'git status --short' : 'https://…/mcp'}
              value={draft.body}
              onChange={(e) => update({ body: e.target.value })}
            />
          </fieldset>

          <div>
            <Button variant="primary" disabled={!draft.name || !draft.body} onClick={() => void run(undefined, 'save')}>
              Save for review
            </Button>
          </div>
        </fieldset>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}

        {data?.rules.map((entry) => (
          <details key={entry.id + entry.version} className="rounded-card border border-border bg-surface p-3.5">
            <summary className="cursor-pointer text-[13px] font-medium text-foreground">
              {entry.trusted && entry.enabled ? (
                <ShieldCheck aria-hidden="true" className="mr-1.5 inline size-4 text-success" />
              ) : (
                <CirclePause aria-hidden="true" className="mr-1.5 inline size-4 text-warning" />
              )}
              {entry.rule.name} · {entry.rule.kind} · {entry.rule.global ? 'Global' : 'Project'} · v{entry.version} · {entry.enabled ? 'Enabled' : 'Disabled'}
            </summary>
            <p className="my-2 text-[12px] text-muted-foreground">
              {entry.rule.kind === 'hook'
                ? `${entry.rule.event} · ${entry.rule.blocking ? 'Blocking' : 'Non-blocking'} · ${entry.rule.repoRoot ? 'Repository' : 'Workspace'} · ${entry.rule.timeout}s · order ${entry.rule.order}`
                : entry.rule.provider}{' '}
              · {entry.rule.step}
            </p>
            {entry.rule.sourceHash && <p className="mb-2 break-all font-mono text-[12px] text-muted-foreground">Repository SHA-256 {entry.rule.sourceHash}</p>}
            <pre className="mb-3 whitespace-pre-wrap break-all rounded-input bg-muted p-2.5 font-mono text-[12.5px]">{entry.rule.body}</pre>
            <fieldset className="flex flex-wrap gap-2" disabled={busy}>
              <Button variant="secondary" onClick={() => void run(entry, entry.enabled ? 'disable' : 'trust')}>
                {entry.enabled ? 'Disable' : 'Trust and enable'}
              </Button>
              {!entry.rule.sourceHash && (
                <Button variant="secondary" onClick={() => setDraft(entry.rule)}>
                  Edit
                </Button>
              )}
              <Button variant="secondary" onClick={() => void run(entry, 'delete')}>
                Remove
              </Button>
            </fieldset>
          </details>
        ))}

        <div className="flex flex-col gap-2">
          <h3 className="text-[13px] font-semibold text-muted-foreground">Recent hook runs</h3>
          {(!data || data.runs.length === 0) && <p className="text-[13px] text-muted-foreground">No hook runs recorded yet.</p>}
          {data?.runs.map((r, i) => (
            <details key={i} className="rounded-card border border-border bg-surface p-3">
              <summary className="cursor-pointer text-[13px]">
                {r.name} · {r.event} · {r.status} · {new Date(r.at).toLocaleString()}
              </summary>
              <pre className="mt-2 whitespace-pre-wrap rounded-input bg-muted p-2 font-mono text-[12.5px]">{r.output}</pre>
            </details>
          ))}
        </div>
      </div>
    </Card>
  )
}
