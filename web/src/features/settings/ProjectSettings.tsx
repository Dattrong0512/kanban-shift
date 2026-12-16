import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { Check, CheckCircle2, FolderGit2, Plus, Search, ShieldCheck, ShieldX, Trash2, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../components'
import { apiErrorMessage } from '../../lib/api'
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
import { AutomationCard } from './ProjectAutomationCard'
import { MemoryCard } from './ProjectMemoryCard'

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
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the verification commands.')))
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
      setError(apiErrorMessage(e, 'The action failed.'))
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
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the permission rules.')))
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
      setError(apiErrorMessage(e, 'The action failed.'))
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
