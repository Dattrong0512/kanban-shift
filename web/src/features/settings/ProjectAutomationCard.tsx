import { useEffect, useMemo, useState } from 'react'
import { CirclePause, RefreshCw, ShieldCheck, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS } from '../../components'
import { api } from '../../lib/api'
import { ProjectJsonEditor, ProjectSettingsSplit } from './ProjectJsonEditor'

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

type AutomationRule = typeof INITIAL_AUTOMATION

interface AutomationEntry {
  id: string
  version: number
  hash: string
  enabled: boolean
  trusted: boolean
  rule: AutomationRule
}

interface AutomationOverview {
  events: string[]
  suggestions: AutomationRule[]
  rules: AutomationEntry[]
  runs: { name: string; event: string; status: string; output: string; at: number }[]
}

interface AutomationJsonRule {
  kind: 'skill' | 'hook' | 'mcp'
  name: string
  body: string
  event?: string
  step?: string
  provider?: string
  order?: number
  timeout?: number
  blocking?: boolean
  global?: boolean
  repoRoot?: boolean
}

interface AutomationJson {
  rules: AutomationJsonRule[]
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function automationKey(kind: string, name: string, global: boolean): string {
  const owner = kind === 'mcp' ? 'project' : global ? '*' : 'project'
  return `${kind}\0${owner}\0${name.trim()}`
}

function serializeAutomationRule(rule: AutomationRule): AutomationJsonRule {
  if (rule.kind === 'hook') {
    return {
      kind: 'hook',
      name: rule.name,
      body: rule.body,
      event: rule.event,
      step: rule.step,
      order: rule.order,
      timeout: rule.timeout,
      blocking: rule.blocking,
      global: rule.global,
      repoRoot: rule.repoRoot,
    }
  }

  if (rule.kind === 'mcp') {
    return {
      kind: 'mcp',
      name: rule.name,
      body: rule.body,
    }
  }

  return {
    kind: 'skill',
    name: rule.name,
    body: rule.body,
    step: rule.step,
    provider: rule.provider,
    global: rule.global,
  }
}

function toFullAutomationRule(item: AutomationJsonRule): AutomationRule {
  return {
    sourceHash: null,
    kind: item.kind,
    name: item.name.trim(),
    body: item.body,
    event: item.event ?? INITIAL_AUTOMATION.event,
    step: item.step ?? INITIAL_AUTOMATION.step,
    provider: item.provider ?? INITIAL_AUTOMATION.provider,
    order: item.order ?? INITIAL_AUTOMATION.order,
    timeout: item.timeout ?? INITIAL_AUTOMATION.timeout,
    blocking: item.blocking ?? INITIAL_AUTOMATION.blocking,
    global: item.kind === 'mcp' ? false : (item.global ?? INITIAL_AUTOMATION.global),
    repoRoot: item.repoRoot ?? INITIAL_AUTOMATION.repoRoot,
  }
}

function sameAutomationRule(existing: AutomationRule, next: AutomationRule): boolean {
  if (existing.kind !== next.kind || existing.name !== next.name || existing.body !== next.body) {
    return false
  }

  if (next.kind === 'mcp') {
    return true
  }

  if (existing.global !== next.global || existing.step !== next.step) {
    return false
  }

  if (next.kind === 'skill') {
    return existing.provider === next.provider
  }

  return (
    existing.event === next.event &&
    existing.order === next.order &&
    existing.timeout === next.timeout &&
    existing.blocking === next.blocking &&
    existing.repoRoot === next.repoRoot
  )
}

function validateAutomationJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with a "rules" array.'
  }

  if (!Array.isArray(parsed.rules)) {
    return '"rules" must be an array.'
  }

  const seen = new Set<string>()

  for (let i = 0; i < parsed.rules.length; i += 1) {
    const item = parsed.rules[i]

    if (!isPlainObject(item)) {
      return `rules[${i}] must be an object.`
    }

    if (item.kind !== 'skill' && item.kind !== 'hook' && item.kind !== 'mcp') {
      return `rules[${i}].kind must be "skill", "hook", or "mcp".`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `rules[${i}].name must be a non-empty string.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `rules[${i}].body must be a non-empty string.`
    }

    if (item.event !== undefined && typeof item.event !== 'string') {
      return `rules[${i}].event must be a string.`
    }

    if (item.step !== undefined && typeof item.step !== 'string') {
      return `rules[${i}].step must be a string.`
    }

    if (item.provider !== undefined && typeof item.provider !== 'string') {
      return `rules[${i}].provider must be a string.`
    }

    if (item.order !== undefined) {
      if (typeof item.order !== 'number' || !Number.isFinite(item.order) || item.order < 0 || item.order > 999) {
        return `rules[${i}].order must be a number between 0 and 999.`
      }
    }

    if (item.timeout !== undefined) {
      if (typeof item.timeout !== 'number' || !Number.isFinite(item.timeout) || item.timeout < 1 || item.timeout > 300) {
        return `rules[${i}].timeout must be a number between 1 and 300.`
      }
    }

    if (item.blocking !== undefined && typeof item.blocking !== 'boolean') {
      return `rules[${i}].blocking must be a boolean.`
    }

    if (item.global !== undefined && typeof item.global !== 'boolean') {
      return `rules[${i}].global must be a boolean.`
    }

    if (item.repoRoot !== undefined && typeof item.repoRoot !== 'boolean') {
      return `rules[${i}].repoRoot must be a boolean.`
    }

    const key = automationKey(item.kind, item.name, Boolean(item.global))

    if (seen.has(key)) {
      return `Duplicate rule entry at rules[${i}].`
    }

    seen.add(key)
  }

  return null
}

export function AutomationCard({ projectId }: { projectId: string }) {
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

  const update = (change: Partial<AutomationRule>) => setDraft({ ...draft, ...change })

  const jsonValue = useMemo<AutomationJson>(
    () => ({
      rules: (data?.rules ?? []).map((entry) => serializeAutomationRule(entry.rule)),
    }),
    [data],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as AutomationJson
    const desired = payload.rules.map(toFullAutomationRule)
    const desiredByKey = new Map(desired.map((rule) => [automationKey(rule.kind, rule.name, rule.global), rule]))
    const currentRules = data?.rules ?? []
    const existingByKey = new Map(currentRules.map((entry) => [automationKey(entry.rule.kind, entry.rule.name, entry.rule.global), entry]))

    const toDelete = currentRules.filter((entry) => !desiredByKey.has(automationKey(entry.rule.kind, entry.rule.name, entry.rule.global)))
    const toSave = desired.filter((rule) => {
      const existing = existingByKey.get(automationKey(rule.kind, rule.name, rule.global))

      if (!existing) {
        return true
      }

      return !sameAutomationRule(existing.rule, rule)
    })

    setBusy(true)
    setError('')

    try {
      for (const entry of toDelete) {
        await api(path + '/' + entry.id, {
          method: 'POST',
          body: { action: 'delete', hash: entry.hash, version: entry.version },
        })
      }

      for (const rule of toSave) {
        await api(path, { method: 'PUT', body: rule })
      }

      setData(await api<AutomationOverview>(path))
    } catch (e) {
      await api<AutomationOverview>(path)
        .then(setData)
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
          title="Automation JSON"
          description="Edit JSON directly and apply to update this project."
          hint="New or updated rules stay disabled until you review and trust them."
          value={jsonValue}
          busy={busy}
          validate={validateAutomationJson}
          onApply={applyJson}
        />
      }
    >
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
    </ProjectSettingsSplit>
  )
}
