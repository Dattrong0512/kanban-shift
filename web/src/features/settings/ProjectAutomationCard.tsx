import { useEffect, useState } from 'react'
import { CirclePause, RefreshCw, ShieldCheck, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS } from '../../components'
import { api } from '../../lib/api'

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
