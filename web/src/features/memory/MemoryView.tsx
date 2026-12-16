import { useCallback, useEffect, useState } from 'react'
import { Archive, BookOpen, CheckCircle2, GitMerge, PencilLine, Search, XCircle } from 'lucide-react'
import { api } from '../../lib/api'
import { EmbeddingSettings } from './EmbeddingSettings'

interface Entry {
  id: string
  kind: string
  state: 'candidate' | 'verified' | 'archived'
  revision: number
  body: string
  sources: string
}

interface Source {
  ticketId: string
  version: number
  runId: string
  evidence: string
  files: string[]
}

const button = 'inline-flex items-center gap-1 rounded-card border border-border px-2 py-1 text-[12px] hover:bg-muted disabled:opacity-50'
const field = 'min-w-0 rounded-card border border-input bg-background px-2 py-1'

export function MemoryView({ projectId }: { projectId: string }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/memory`
  const [entries, setEntries] = useState<Entry[]>([])
  const [query, setQuery] = useState('')
  const [draft, setDraft] = useState('')
  const [editing, setEditing] = useState<Entry | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [related, setRelated] = useState<{ key: string; matches: Entry[] } | null>(null)
  const findRelated = async (entry: Entry) => {
    setBusy(true)
    setError('')
    setRelated(null)
    try {
      const matches = await api<Entry[]>(path + '/' + entry.id + '/related?revision=' + entry.revision)
      setRelated({ key: entry.id + '/' + entry.revision, matches })
    } catch {
      setError('Could not find related entries.')
    } finally {
      setBusy(false)
    }
  }
  const [version, setVersion] = useState(0)
  const refresh = useCallback(() => setVersion((v) => v + 1), [])
  useEffect(() => {
    const controller = new AbortController()
    const timer = setTimeout(() => {
      api<Entry[]>(path + '?q=' + encodeURIComponent(query), { signal: controller.signal })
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

  const change = async (action: string, entry?: Entry | null, target?: Entry) => {
    setBusy(true)
    setError('')
    try {
      setRelated(null)
      await api(path, { method: 'POST', body: { action, id: entry?.id, revision: entry?.revision ?? 0, body: draft.trim(), targetId: target?.id, targetRevision: target?.revision } })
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
    <section className="h-full overflow-auto p-4 text-[13px]" aria-label="Project memory">
      <div className="mx-auto flex max-w-3xl flex-col gap-3">
        <h1 className="flex items-center gap-2 font-serif text-[24px] font-medium leading-tight"><BookOpen size={20} /> Project memory</h1>
        <p className="text-muted-foreground">Only verified entries can appear in a workflow brief. Edits require verification again.</p>
        <EmbeddingSettings path={path} refresh={refresh} />
        <label className="flex items-center gap-2"><Search size={16} />
          <input aria-label="Search memory" className={field + ' flex-1'} placeholder="Search project knowledge…" value={query} onChange={(e) => setQuery(e.target.value)} />
          <button className={button} onClick={refresh}>Refresh</button>
        </label>
        <textarea aria-label="Memory text" className={field} rows={3} maxLength={2000} value={draft}
          onChange={(e) => setDraft(e.target.value)} placeholder="Record a reusable project fact…" />
        <div className="flex gap-2">
          <button disabled={busy || !draft.trim()} className={button} onClick={() => void change(editing ? 'edit' : 'add', editing)}>
            {editing ? 'Save as candidate' : 'Add candidate'}
          </button>
          {editing && <button className={button} onClick={() => {
            setEditing(null)
            setDraft('')
          }}>Cancel</button>}
        </div>
        {error && <p role="alert" className="flex items-center gap-1 text-danger"><XCircle size={16} />{error}</p>}
        {entries.length === 0 && <p className="text-muted-foreground">No matching entries.</p>}
        {entries.map((entry) => {
          const sources = JSON.parse(entry.sources) as Source[]
          return (
            <article key={entry.id} className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
              <div className="flex items-center gap-1 text-[12px] text-muted-foreground">
                {entry.state === 'verified' ? <CheckCircle2 size={14} className="text-success" /> : entry.state === 'archived' ? <Archive size={14} /> : <BookOpen size={14} />}
                {entry.state} · {entry.kind} · v{entry.revision}
              </div>
              <p className="whitespace-pre-wrap break-words">{entry.body}</p>
              {sources.length > 0 && <details>
                <summary className="cursor-pointer text-link">Evidence ({sources.length})</summary>
                {sources.map((s) => <p className="break-words" key={s.runId}>{s.ticketId} v{s.version} · {s.evidence} {s.files.join(', ')}</p>)}
              </details>}
              <fieldset disabled={busy} className="flex flex-wrap gap-2">
                {entry.state !== 'verified' && <button className={button} onClick={() => void change('verify', entry)}><CheckCircle2 size={14} />Verify</button>}
                <button className={button} onClick={() => {
                  setEditing(entry)
                  setDraft(entry.body)
                }}><PencilLine size={14} />Edit</button>
                {entry.state !== 'archived' && <button className={button} onClick={() => void change('archive', entry)}><Archive size={14} />Archive</button>}
                {entry.state === 'verified' && <button className={button} onClick={() => void findRelated(entry)}>
                  <Search size={14} />Find similar
                </button>}
                <label className={button}><GitMerge size={14} />
                  <select aria-label="Merge into" className="max-w-44 bg-background" value="" onChange={(e) => {
                    const target = entries.find((m) => m.id === e.target.value)
                    if (target && window.confirm('Archive this entry and transfer its sources to “' + target.body + '”?')) {
                      void change('merge', entry, target)
                    }
                  }}>
                    <option value="">Merge into…</option>
                    {entries.filter((m) => m.id !== entry.id && m.state !== 'archived').map((m) => <option key={m.id} value={m.id}>{m.body.slice(0, 80)}</option>)}
                  </select>
                </label>
              </fieldset>
              {related?.key === entry.id + '/' + entry.revision && <div className="rounded-card bg-muted p-2">
                <p role="status">{related.matches.length ? 'Similar verified entries' : 'No suggestions. Check embedding settings or verify more entries.'}</p>
                {related.matches.map((target) => <div className="mt-2 flex items-center justify-between gap-2" key={target.id}>
                  <p className="break-words">{target.body}</p>
                  <button disabled={busy} className={button} onClick={() => {
                    if (window.confirm('Archive this entry and transfer its sources to “' + target.body + '”?')) {
                      void change('merge', entry, target)
                    }
                  }}><GitMerge size={14} />Merge into this</button>
                </div>)}
              </div>}
            </article>
          )
        })}
      </div>
    </section>
  )
}
