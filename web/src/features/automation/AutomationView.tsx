import { useEffect, useState } from 'react'
import { Blocks, CirclePause, ShieldCheck, XCircle } from 'lucide-react'
import { api } from '../../lib/api'

const initial = {
  sourceHash: null as string | null, kind: 'skill', name: '', body: '', event: 'BeforeStepStart', step: '*', provider: '*', order: 10,
  timeout: 60, blocking: false, global: false, repoRoot: false,
}
interface Entry {
  id: string
  version: number
  hash: string
  enabled: boolean
  trusted: boolean
  rule: typeof initial
}
interface Overview {
  events: string[]
  suggestions: (typeof initial)[]
  rules: Entry[]
  runs: { name: string; event: string; status: string; output: string; at: number }[]
}
const input = 'rounded-card border border-input bg-background px-2 py-1'
const button = 'rounded-card border border-border px-2 py-1 hover:bg-muted disabled:opacity-50'

export function AutomationView({ projectId }: { projectId: string }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/automation`
  const [data, setData] = useState<Overview | null>(null)
  const [draft, setDraft] = useState(initial)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  useEffect(() => {
    api<Overview>(path).then(setData).catch(() => setError('Cannot load automation.'))
  }, [path])

  const run = async (entry?: Entry, action?: string) => {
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
        setDraft(initial)
      }
      setData(await api<Overview>(path))
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not update automation.')
    } finally {
      setBusy(false)
    }
  }

  const update = (change: Partial<typeof initial>) => setDraft({ ...draft, ...change })
  return (
    <section className="h-full overflow-auto p-4 text-[13px]">
      <div className="mx-auto flex max-w-3xl flex-col gap-3">
        <h1 className="flex items-center gap-2 font-serif text-[24px] font-medium leading-tight"><Blocks size={20} /> Automation</h1>
        <p className="text-muted-foreground">Review each saved version before enabling it. A project entry overrides the global entry with the same kind and name, even when disabled.</p>
        {!!data?.suggestions.length && <details>
          <summary className="cursor-pointer">Repository suggests {data.suggestions.length} hooks · Review</summary>
          {data.suggestions.map((rule) => <button className={button} key={rule.name} onClick={() => setDraft(rule)}>Review {rule.name}</button>)}
        </details>}
        {draft.sourceHash && <p role="status">Repository suggestion from .kanbanshift/hooks.json. Saving replaces the project hook of the same name and disables it until reviewed.
          <button className={button} onClick={() => setDraft(initial)}>Cancel</button></p>}
        <fieldset disabled={busy} className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
          <fieldset className="flex flex-col gap-2" disabled={!!draft.sourceHash}>
          <div className="flex flex-wrap items-center gap-2">
            <select aria-label="Entry type" value={draft.kind} className={input} onChange={(e) => setDraft({ ...initial, kind: e.target.value })}>
              <option value="skill">Skill</option><option value="hook">Hook</option><option value="mcp">MCP read tool</option>
            </select>
            <input aria-label="Name" value={draft.name} className={input} placeholder={draft.kind === 'mcp' ? 'Exact tool name' : 'Name'} onChange={(e) => update({ name: e.target.value })} />
            {draft.kind !== 'mcp' && <label><input type="checkbox" checked={draft.global} onChange={(e) => update({ global: e.target.checked })} /> All projects</label>}
          </div>
          {draft.kind !== 'mcp' && <div className="flex flex-wrap gap-2">
            <select aria-label="Workflow step" className={input} value={draft.step} onChange={(e) => update({ step: e.target.value })}>
              <option value="*">All steps</option>
              {['backlog', 'explain', 'plan', 'planReview', 'implement', 'testing', 'codeReview', 'done'].map((s) => <option key={s}>{s}</option>)}
            </select>
            {draft.kind === 'skill' && <select aria-label="Provider" className={input} value={draft.provider} onChange={(e) => update({ provider: e.target.value })}>
              <option value="*">All agents</option><option value="claudeCode">Claude Code</option><option value="codex">Codex</option>
            </select>}
          </div>}
          {draft.kind === 'hook' && <>
            <div className="flex flex-wrap items-center gap-2">
              <select aria-label="Hook event" value={draft.event} className={input} onChange={(e) => update({ event: e.target.value, blocking: false })}>
                {data?.events.map((name) => <option key={name}>{name}</option>)}
              </select>
              <label>Order <input className={input + ' w-16'} type="number" value={draft.order} onChange={(e) => update({ order: Number(e.target.value) })} /></label>
              <label>Timeout (s) <input className={input + ' w-16'} type="number" value={draft.timeout} onChange={(e) => update({ timeout: Number(e.target.value) })} /></label>
              <label><input type="checkbox" checked={draft.repoRoot} onChange={(e) => update({ repoRoot: e.target.checked })} /> Repository root</label>
              {draft.event.startsWith('Before') && <label><input type="checkbox" checked={draft.blocking} onChange={(e) => update({ blocking: e.target.checked })} /> Block on failure</label>}
            </div>
            <p>Single command only. Supports echo, dir, ver, Git status/diff/log/rev-parse and dotnet build/test/format. Build commands can execute project code.</p>
          </>}
          {draft.kind === 'skill' && <label>Import SKILL.md <input type="file" accept=".md" onChange={async (e) => {
            const file = e.target.files?.[0]
            if (file && file.size <= 64000) {
              update({ body: await file.text() })
            }
          }} /></label>}
          {draft.kind === 'mcp' && <p>Approving allows this project to send tool arguments to the endpoint. Use an HTTPS or loopback URL without credentials. Only explicitly read-only tools are accepted.</p>}
          <textarea className={input + ' font-mono text-[12px]'} rows={draft.kind === 'skill' ? 7 : 2} aria-label="Definition"
            placeholder={draft.kind === 'skill' ? 'Skill Markdown' : draft.kind === 'hook' ? 'git status --short' : 'https://…/mcp'}
            value={draft.body} onChange={(e) => update({ body: e.target.value })} />
          </fieldset>
          <button className={button + ' self-start'} disabled={!draft.name || !draft.body} onClick={() => void run(undefined, 'save')}>Save for review</button>
        </fieldset>
        {error && <p role="alert" className="flex gap-1 text-danger"><XCircle size={16} /> {error}</p>}
        {data?.rules.map((entry) => (
          <details key={entry.id + entry.version} className="rounded-card border border-border p-3">
            <summary className="cursor-pointer">
              {entry.trusted && entry.enabled ? <ShieldCheck className="inline text-success" size={16} /> : <CirclePause className="inline text-warning" size={16} />}
              {' '}{entry.rule.name} · {entry.rule.kind} · {entry.rule.global ? 'Global' : 'Project'} · v{entry.version} · {entry.enabled ? 'Enabled' : 'Disabled'}
            </summary>
            <p className="my-2 text-muted-foreground">{entry.rule.kind === 'hook' ? entry.rule.event + ' · ' + (entry.rule.blocking ? 'Blocking' : 'Non-blocking') + ' · ' + (entry.rule.repoRoot ? 'Repository' : 'Workspace') + ' · ' + entry.rule.timeout + 's · order ' + entry.rule.order : entry.rule.provider} · {entry.rule.step}</p>
            {entry.rule.sourceHash && <p className="break-all">Repository SHA-256 {entry.rule.sourceHash}</p>}
            <pre className="mb-2 whitespace-pre-wrap break-all rounded-card bg-muted p-2">{entry.rule.body}</pre>
            <fieldset className="flex gap-2" disabled={busy}>
              <button className={button} onClick={() => void run(entry, entry.enabled ? 'disable' : 'trust')}>{entry.enabled ? 'Disable' : 'Trust and enable'}</button>
              {!entry.rule.sourceHash && <button className={button} onClick={() => setDraft(entry.rule)}>Edit</button>}
              <button className={button} onClick={() => void run(entry, 'delete')}>Remove</button>
            </fieldset>
          </details>
        ))}
        <div className="flex items-center justify-between"><h2 className="font-semibold">Recent hook runs</h2><button className={button} onClick={() => void run()}>Refresh</button></div>
        {data?.runs.map((r, i) => <details key={i}><summary>{r.name} · {r.event} · {r.status} · {new Date(r.at).toLocaleString()}</summary><pre className="whitespace-pre-wrap">{r.output}</pre></details>)}
      </div>
    </section>
  )
}
