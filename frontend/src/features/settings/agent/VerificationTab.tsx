import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { Check, CheckCircle2, Plus, Search, Trash2 } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import { apiErrorMessage } from '../../../lib/api'
import {
  addVerification,
  approveVerification,
  detectVerification,
  listVerification,
  removeVerification,
  type VerificationCommand,
} from '../../workflow/workflowApi'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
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
  const [listError, setListError] = useState<string | null>(null)
  const [formError, setFormError] = useState<string | null>(null)
  const [formStatus, setFormStatus] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [suggestionsRefreshKey, setSuggestionsRefreshKey] = useState(0)
  const [syncToken, setSyncToken] = useState(0)
  const [name, setName] = useState('')
  const [command, setCommand] = useState('')
  const [cwd, setCwd] = useState('')
  const [timeout, setTimeoutSeconds] = useState('600')
  const [reportPath, setReportPath] = useState('')
  const [required, setRequired] = useState(true)

  const load = useCallback(
    () =>
      listVerification(projectId)
        .then((r) => {
          setCommands(r.commands)
          setListError(null)
        })
        .catch((e: unknown) => setListError(apiErrorMessage(e, 'Could not load the verification commands.'))),
    [projectId],
  )

  useEffect(() => {
    void load()
  }, [load, externalRefreshKey])

  const actList = async (action: () => Promise<unknown>) => {
    setBusy(true)
    setListError(null)
    setFormError(null)
    setFormStatus(null)

    try {
      await action()
      await load()
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
      return true
    } catch (e) {
      setListError(apiErrorMessage(e, 'The action failed.'))
      return false
    } finally {
      setBusy(false)
    }
  }

  const add = async (e: FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setFormError(null)
    setFormStatus(null)
    setListError(null)

    try {
      await addVerification(projectId, {
        name: name.trim(),
        command: command.trim(),
        cwd: cwd.trim() || undefined,
        timeoutSeconds: Number(timeout) || 600,
        required,
        reportPath: reportPath.trim() || undefined,
      })
      setName('')
      setCommand('')
      setCwd('')
      setReportPath('')
      await load()
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
      setFormStatus('Added verification command.')
    } catch (err) {
      setFormError(apiErrorMessage(err, 'The action failed.'))
    } finally {
      setBusy(false)
    }
  }

  const handleSuggestionTrusted = useCallback(async () => {
    await load()
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }, [load])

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
    setListError(null)
    setFormError(null)
    setFormStatus(null)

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
          // The JSON has no report file, so an edited command keeps the one it had.
          reportPath: current.find((c) => verificationKey(c.command, c.cwd ?? '') === verificationKey(item.command, item.cwd))?.reportPath ?? undefined,
        })

        if (item.approved && created && created.status === 'proposed') {
          await approveVerification(created.id)
        }
      }

      const fresh = await listVerification(projectId)
      setCommands(fresh.commands)
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
    } catch (e) {
      await listVerification(projectId)
        .then((r) => setCommands(r.commands))
        .catch(() => undefined)
      setSuggestionsRefreshKey((value) => value + 1)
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
          syncToken={syncToken + externalRefreshKey}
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
            <p className="text-ui text-muted-foreground">Approve commands KanbanShift runs in ticket workspaces before code review.</p>
          </div>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => {
              void actList(() => detectVerification(projectId))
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
            onTrusted={handleSuggestionTrusted}
          />

          <FormFeedback error={listError} />

          {commands && commands.length === 0 && <p className="text-ui text-muted-foreground">No commands yet. Detect from the repository or add one below.</p>}
          {commands && commands.length > 0 && (
            <ul aria-label="Verification commands" className="flex flex-col gap-2">
              {commands.map((c) => (
                <li key={c.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-ui">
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
                  <span className="min-w-0 flex-1 truncate font-mono text-code text-muted-foreground" title={c.command}>
                    {c.cwd ? `${c.cwd}> ` : ''}
                    {c.command}
                  </span>
                  {c.reportPath && (
                    <span className="min-w-0 truncate text-meta text-muted-foreground" title={c.reportPath}>
                      report: {c.reportPath}
                    </span>
                  )}
                  {!c.required && <span className="text-meta text-muted-foreground">optional</span>}
                  {c.status === 'proposed' && (
                    <Button variant="secondary" disabled={busy} onClick={() => void actList(() => approveVerification(c.id))}>
                      <Check aria-hidden="true" className="size-4" />
                      Approve
                    </Button>
                  )}
                  <Button
                    variant="icon"
                    disabled={busy}
                    onClick={() => void actList(() => removeVerification(c.id))}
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
              <input value={command} onChange={(e) => setCommand(e.target.value)} placeholder="npm test" className={`${FIELD_INPUT_CLASS} font-mono text-code`} />
            </Field>
            <Field id="settings-verify-cwd" label="Folder" className="min-w-0">
              <input value={cwd} onChange={(e) => setCwd(e.target.value)} placeholder="workspace root" className={`${FIELD_INPUT_CLASS} font-mono text-code`} />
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
            <Field
              id="settings-verify-report"
              label="Report file (optional)"
              hint="A JUnit .xml or .trx file that the command writes, inside its folder. You can use *. Keep it in .gitignore. Playwright and most dotnet test commands need none."
              className="min-w-0 @[480px]:col-span-2"
            >
              <input
                value={reportPath}
                onChange={(e) => setReportPath(e.target.value)}
                placeholder="reports/junit.xml"
                className={`${FIELD_INPUT_CLASS} font-mono text-code`}
              />
            </Field>
            <label className="flex items-center gap-2 text-ui text-foreground @[480px]:col-span-2">
              <input type="checkbox" checked={required} onChange={(e) => setRequired(e.target.checked)} />
              <span>Required (a failure sends the ticket back to Implement)</span>
            </label>
            <div className="flex flex-col gap-2 @[480px]:col-span-2">
              <div>
                <Button type="submit" variant="primary" disabled={busy || !name.trim() || !command.trim()}>
                  <Plus aria-hidden="true" className="size-4" />
                  Add command
                </Button>
              </div>
              <FormFeedback error={formError} status={formStatus} />
            </div>
          </form>
        </div>
      </Card>
    </ProjectSettingsSplit>
  )
}
