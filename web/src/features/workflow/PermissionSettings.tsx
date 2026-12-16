import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { Plus, ShieldCheck, ShieldX, Trash2, XCircle } from 'lucide-react'
import { ApiError } from '../../lib/api'
import {
  addPermissionRule,
  listPermissionRules,
  removePermissionRule,
  type PermissionRuleDecision,
  type PermissionRuleKind,
  type PermissionRules,
} from '../../lib/permissions'

const button =
  'inline-flex h-7 items-center gap-1 rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50'

/**
 * D15: what agents may do in this project. Built-in tiers are fixed (always denied / allowed without asking); the user
 * adds allow and deny rules here or from an approval card. Deny rules win; nothing overrides the always-denied list.
 */
export function PermissionSettings({ projectId }: { projectId: string }) {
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
    <details className="border-b border-border p-3 text-[13px]">
      <summary className="cursor-pointer text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Agent permissions</summary>

      {data && (
        <div className="mt-2 grid gap-2 text-[12px] md:grid-cols-2">
          <section aria-label="Always denied">
            <h4 className="flex items-center gap-1 font-semibold text-danger">
              <ShieldX aria-hidden="true" className="size-3.5" /> Always denied
            </h4>
            <ul className="ml-4 list-disc text-muted-foreground">
              {data.builtIn.alwaysDenied.map((t) => (
                <li key={t}>{t}</li>
              ))}
            </ul>
          </section>
          <section aria-label="Allowed without asking">
            <h4 className="flex items-center gap-1 font-semibold text-success">
              <ShieldCheck aria-hidden="true" className="size-3.5" /> Allowed without asking
            </h4>
            <ul className="ml-4 list-disc text-muted-foreground">
              {data.builtIn.alwaysAllowed.map((t) => (
                <li key={t}>{t}</li>
              ))}
            </ul>
          </section>
        </div>
      )}
      <p className="mt-2 text-[12px] text-muted-foreground">Anything else asks you in the chat. Your rules below apply first; deny wins.</p>

      {data && data.rules.length === 0 && <p className="mt-2 text-[12px] text-muted-foreground">No rules yet.</p>}
      {data && data.rules.length > 0 && (
        <ul aria-label="Permission rules" className="mt-2 flex flex-col gap-1">
          {data.rules.map((r) => (
            <li key={r.id} className="flex items-center gap-2 rounded-card border border-border px-2 py-1 text-[12px]">
              {r.decision === 'allow' ? (
                <span className="inline-flex shrink-0 items-center gap-1 text-success">
                  <ShieldCheck aria-hidden="true" className="size-3.5" /> Allow
                </span>
              ) : (
                <span className="inline-flex shrink-0 items-center gap-1 text-danger">
                  <ShieldX aria-hidden="true" className="size-3.5" /> Deny
                </span>
              )}
              <span className="shrink-0 text-muted-foreground">{r.kind === 'command' ? 'command' : 'tool'}</span>
              <span className="min-w-0 flex-1 truncate font-mono" title={r.pattern}>
                {r.pattern}
              </span>
              <span className="shrink-0 text-muted-foreground">{r.ticketId ? 'this ticket only' : 'project'}</span>
              <button
                type="button"
                disabled={busy}
                onClick={() => void act(() => removePermissionRule(projectId, r.id))}
                aria-label={`Remove rule ${r.pattern}`}
                title="Remove"
                className={button}
              >
                <Trash2 aria-hidden="true" className="size-3.5" />
              </button>
            </li>
          ))}
        </ul>
      )}

      <form onSubmit={add} aria-label="Add permission rule" className="mt-3 flex flex-wrap items-center gap-2 text-[12px]">
        <label className="sr-only" htmlFor="rule-decision">
          Decision
        </label>
        <select
          id="rule-decision"
          value={decision}
          onChange={(e) => setDecision(e.target.value as PermissionRuleDecision)}
          className="h-7 rounded-card border border-border bg-background px-1"
        >
          <option value="allow">Allow</option>
          <option value="deny">Deny</option>
        </select>
        <label className="sr-only" htmlFor="rule-kind">
          Kind
        </label>
        <select
          id="rule-kind"
          value={kind}
          onChange={(e) => setKind(e.target.value as PermissionRuleKind)}
          className="h-7 rounded-card border border-border bg-background px-1"
        >
          <option value="command">Command</option>
          <option value="tool">Tool</option>
        </select>
        <label className="sr-only" htmlFor="rule-pattern">
          Pattern
        </label>
        <input
          id="rule-pattern"
          value={pattern}
          onChange={(e) => setPattern(e.target.value)}
          placeholder={kind === 'command' ? 'npm install *' : 'WebFetch'}
          className="h-7 min-w-48 flex-1 rounded-card border border-border bg-background px-2 font-mono placeholder:text-muted-foreground"
        />
        <button type="submit" disabled={busy || !pattern.trim()} className={button}>
          <Plus aria-hidden="true" className="size-3.5" /> Add rule
        </button>
      </form>
      <p className="mt-1 text-[12px] text-muted-foreground">A trailing * matches any command that starts with the text before it.</p>

      {error && (
        <p role="alert" className="mt-2 flex items-center gap-1 text-[12px] text-danger">
          <XCircle aria-hidden="true" className="size-3.5" /> {error}
        </p>
      )}
    </details>
  )
}
