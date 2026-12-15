import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { Check, CheckCircle2, Plus, Search, Trash2, XCircle } from 'lucide-react'
import { ApiError } from '../../lib/api'
import {
  addVerification,
  approveVerification,
  detectVerification,
  listVerification,
  removeVerification,
  type VerificationCommand,
} from '../../lib/workflow'

const button =
  'inline-flex h-7 items-center gap-1 rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50'

/**
 * D10: the project's verification commands. Detected commands are only suggestions until the user approves them;
 * a command the user types is approved by that act. KanbanShift runs them, never the agent.
 */
export function VerificationSettings({ projectId, open }: { projectId: string; open: boolean }) {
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
    <details open={open} className="border-b border-border p-3 text-[13px]">
      <summary className="cursor-pointer text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Verification commands</summary>
      <p className="mt-2 text-[12px] text-muted-foreground">
        KanbanShift runs the approved commands in the ticket's workspace. Suggestions from the repository do nothing until you approve them.
      </p>

      {commands && commands.length === 0 && <p className="mt-2 text-[12px] text-muted-foreground">No commands yet.</p>}
      {commands && commands.length > 0 && (
        <ul aria-label="Verification commands" className="mt-2 flex flex-col gap-1">
          {commands.map((c) => (
            <li key={c.id} className="flex items-center gap-2 rounded-card border border-border px-2 py-1 text-[12px]">
              {c.status === 'approved' ? (
                <span className="inline-flex shrink-0 items-center gap-1 text-success">
                  <CheckCircle2 aria-hidden="true" className="size-3.5" /> Approved
                </span>
              ) : (
                <span className="inline-flex shrink-0 items-center gap-1 text-warning">
                  <Search aria-hidden="true" className="size-3.5" /> Suggested
                </span>
              )}
              <span className="shrink-0 font-medium">{c.name}</span>
              <span className="min-w-0 flex-1 truncate font-mono text-muted-foreground" title={c.command}>
                {c.cwd ? `${c.cwd}> ` : ''}
                {c.command}
              </span>
              {!c.required && <span className="shrink-0 text-muted-foreground">optional</span>}
              {c.status === 'proposed' && (
                <button type="button" disabled={busy} onClick={() => void act(() => approveVerification(c.id))} className={button}>
                  <Check aria-hidden="true" className="size-3.5" /> Approve
                </button>
              )}
              <button
                type="button"
                disabled={busy}
                onClick={() => void act(() => removeVerification(c.id))}
                aria-label={`Remove ${c.name}`}
                title="Remove"
                className={button}
              >
                <Trash2 aria-hidden="true" className="size-3.5" />
              </button>
            </li>
          ))}
        </ul>
      )}

      <div className="mt-2">
        <button type="button" disabled={busy} onClick={() => void act(() => detectVerification(projectId))} className={button}>
          <Search aria-hidden="true" className="size-3.5" /> Detect from repository
        </button>
      </div>

      <form onSubmit={add} aria-label="Add verification command" className="mt-3 grid grid-cols-[auto_1fr] items-center gap-x-2 gap-y-1.5 text-[12px]">
        <label htmlFor="verify-name">Name</label>
        <input id="verify-name" value={name} onChange={(e) => setName(e.target.value)} className="h-7 rounded-card border border-border bg-background px-2" />
        <label htmlFor="verify-command">Command</label>
        <input
          id="verify-command"
          value={command}
          onChange={(e) => setCommand(e.target.value)}
          placeholder="npm test"
          className="h-7 rounded-card border border-border bg-background px-2 font-mono placeholder:text-muted-foreground"
        />
        <label htmlFor="verify-cwd">Folder</label>
        <input
          id="verify-cwd"
          value={cwd}
          onChange={(e) => setCwd(e.target.value)}
          placeholder="workspace root"
          className="h-7 rounded-card border border-border bg-background px-2 font-mono placeholder:text-muted-foreground"
        />
        <label htmlFor="verify-timeout">Timeout (s)</label>
        <input
          id="verify-timeout"
          type="number"
          min={5}
          max={7200}
          value={timeout}
          onChange={(e) => setTimeoutSeconds(e.target.value)}
          className="h-7 w-24 rounded-card border border-border bg-background px-2"
        />
        <span />
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={required} onChange={(e) => setRequired(e.target.checked)} /> Required (a failure sends the ticket back to Implement)
        </label>
        <span />
        <button type="submit" disabled={busy || !name.trim() || !command.trim()} className={`${button} justify-self-start`}>
          <Plus aria-hidden="true" className="size-3.5" /> Add command
        </button>
      </form>

      {error && (
        <p role="alert" className="mt-2 flex items-center gap-1 text-[12px] text-danger">
          <XCircle aria-hidden="true" className="size-3.5" /> {error}
        </p>
      )}
    </details>
  )
}
