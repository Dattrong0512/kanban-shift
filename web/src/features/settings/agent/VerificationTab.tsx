import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { Check, CheckCircle2, Plus, Search, Trash2, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../../components'
import { apiErrorMessage } from '../../../lib/api'
import {
  addVerification,
  approveVerification,
  detectVerification,
  listVerification,
  removeVerification,
  type VerificationCommand,
} from '../../../lib/workflow'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import { isPlainObject } from './automationApi'
import { validateVerificationEditorWithSchema } from './manifestSchema'

const VERIFICATION_SUGGESTION_CATEGORIES = ['verification'] as const

interface VerificationJsonCommand {
  name: string
  command: string
  cwd?: string | null
  timeoutSeconds?: number
  required?: boolean
  approved?: boolean
}

interface VerificationJson {
  commands: VerificationJsonCommand[]
}

function verificationKey(command: string, cwd: string): string {
  return `${command.trim()}\0${cwd.trim()}`
}

function validateVerificationJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with a "commands" array.'
  }

  if (!Array.isArray(parsed.commands)) {
    return '"commands" must be an array.'
  }

  const seen = new Set<string>()

  for (let i = 0; i < parsed.commands.length; i += 1) {
    const item = parsed.commands[i]

    if (!isPlainObject(item)) {
      return `commands[${i}] must be an object.`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `commands[${i}].name must be a non-empty string.`
    }

    if (typeof item.command !== 'string' || item.command.trim().length === 0) {
      return `commands[${i}].command must be a non-empty string.`
    }

    if (/[\r\n]/.test(item.command)) {
      return `commands[${i}].command must be a single line.`
    }

    if (item.cwd !== undefined && item.cwd !== null && typeof item.cwd !== 'string') {
      return `commands[${i}].cwd must be a string or null.`
    }

    if (item.timeoutSeconds !== undefined) {
      if (typeof item.timeoutSeconds !== 'number' || !Number.isFinite(item.timeoutSeconds) || item.timeoutSeconds < 5 || item.timeoutSeconds > 7200) {
        return `commands[${i}].timeoutSeconds must be a number between 5 and 7200.`
      }
    }

    if (item.required !== undefined && typeof item.required !== 'boolean') {
      return `commands[${i}].required must be a boolean.`
    }

    if (item.approved !== undefined && typeof item.approved !== 'boolean') {
      return `commands[${i}].approved must be a boolean.`
    }

    const key = verificationKey(item.command, typeof item.cwd === 'string' ? item.cwd : '')

    if (seen.has(key)) {
      return `Duplicate command entry at commands[${i}].`
    }

    seen.add(key)
  }

  return null
}

/** Settings -> AI agent -> Verification: approved test/build commands with live Verification JSON editor. */
export function VerificationTab({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const [commands, setCommands] = useState<VerificationCommand[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [suggestionsRefreshKey, setSuggestionsRefreshKey] = useState(0)
  const [name, setName] = useState('')
  const [command, setCommand] = useState('')
  const [cwd, setCwd] = useState('')
  const [timeout, setTimeoutSeconds] = useState('600')
  const [required, setRequired] = useState(true)

  const load = useCallback(
    () =>
      listVerification(projectId)
        .then((r) => setCommands(r.commands))
        .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the verification commands.'))),
    [projectId],
  )

  useEffect(() => {
    void load()
  }, [load])

  const act = async (action: () => Promise<unknown>) => {
    setBusy(true)
    setError(null)

    try {
      await action()
      await load()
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

  const jsonValue = useMemo<VerificationJson>(
    () => ({
      commands: (commands ?? []).map((c) => ({
        name: c.name,
        command: c.command,
        cwd: c.cwd || null,
        timeoutSeconds: c.timeoutSeconds,
        required: c.required,
        approved: c.status === 'approved',
      })),
    }),
    [commands],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as VerificationJson
    const desired = payload.commands.map((item) => ({
      name: item.name.trim(),
      command: item.command.trim(),
      cwd: (item.cwd ?? '').trim(),
      timeoutSeconds: item.timeoutSeconds ?? 600,
      required: item.required ?? true,
      approved: item.approved ?? true,
    }))

    const desiredByKey = new Map(desired.map((item) => [verificationKey(item.command, item.cwd), item]))
    const current = commands ?? []
    const toRemove: VerificationCommand[] = []
    const toApprove: VerificationCommand[] = []
    const keptKeys = new Set<string>()

    for (const existing of current) {
      const key = verificationKey(existing.command, existing.cwd ?? '')
      const target = desiredByKey.get(key)

      if (!target) {
        toRemove.push(existing)
        continue
      }

      const definitionChanged =
        existing.name !== target.name ||
        existing.timeoutSeconds !== target.timeoutSeconds ||
        existing.required !== target.required

      if (definitionChanged) {
        toRemove.push(existing)
        continue
      }

      keptKeys.add(key)

      if (existing.status === 'proposed' && target.approved) {
        toApprove.push(existing)
      }
    }

    const toAdd = desired.filter((item) => !keptKeys.has(verificationKey(item.command, item.cwd)))

    setBusy(true)
    setError(null)

    try {
      for (const existing of toRemove) {
        await removeVerification(existing.id)
      }

      for (const existing of toApprove) {
        await approveVerification(existing.id)
      }

      for (const item of toAdd) {
        const created = await addVerification(projectId, {
          name: item.name,
          command: item.command,
          cwd: item.cwd || undefined,
          timeoutSeconds: item.timeoutSeconds,
          required: item.required,
        })

        if (item.approved && created && created.status === 'proposed') {
          await approveVerification(created.id)
        }
      }

      const fresh = await listVerification(projectId)
      setCommands(fresh.commands)
    } catch (e) {
      await listVerification(projectId)
        .then((r) => setCommands(r.commands))
        .catch(() => undefined)
      throw e
    } finally {
      setBusy(false)
    }
  }

  return (
    <ProjectSettingsSplit
      editor={
        <ProjectJsonEditor
          title="Verification JSON"
          description="Edit JSON directly and apply to update this project."
          value={jsonValue}
          busy={busy}
          schemaDef="verificationManifest"
          validateWithSchema={validateVerificationEditorWithSchema}
          validate={validateVerificationJson}
          onApply={applyJson}
        />
      }
    >
      <Card as="section" aria-label="Verification" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Verification</CardTitle>
            <p className="text-[13px] text-muted-foreground">Approve commands KanbanShift runs in ticket workspaces before code review.</p>
          </div>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => {
              void act(() => detectVerification(projectId))
              setSuggestionsRefreshKey((value) => value + 1)
            }}
          >
            <Search aria-hidden="true" className="size-4" />
            Detect from repository
          </Button>
        </CardHeader>

        <div className="@container flex flex-col gap-4 p-4">
          <RepositorySuggestionsSection
            projectId={projectId}
            categories={VERIFICATION_SUGGESTION_CATEGORIES}
            refreshKey={suggestionsRefreshKey + externalRefreshKey}
            onTrusted={load}
          />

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

          <form onSubmit={(e) => void add(e)} aria-label="Add verification command" className="grid gap-3 rounded-card border border-border bg-surface p-3.5 @[480px]:grid-cols-2">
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
    </ProjectSettingsSplit>
  )
}
