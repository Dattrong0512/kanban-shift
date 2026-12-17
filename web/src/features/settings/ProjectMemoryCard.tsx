import { useCallback, useEffect, useMemo, useState } from 'react'
import { Archive, BookOpen, CheckCircle2, GitMerge, PencilLine, RefreshCw, Search } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS } from '../../components'
import { api } from '../../lib/api'
import { EmbeddingSettings } from '../memory/EmbeddingSettings'
import { FormFeedback } from './agent/FormFeedback'
import { ProjectJsonEditor, ProjectSettingsSplit } from './ProjectJsonEditor'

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

interface MemoryJsonEntry {
  id?: string
  body: string
  state?: 'candidate' | 'verified' | 'archived'
}

interface MemoryJson {
  entries: MemoryJsonEntry[]
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function normalizeMemoryBody(body: string): string {
  return body.trim().replace(/\s+/g, ' ').toUpperCase()
}

function validateMemoryJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with an "entries" array.'
  }

  if (!Array.isArray(parsed.entries)) {
    return '"entries" must be an array.'
  }

  for (let i = 0; i < parsed.entries.length; i += 1) {
    const item = parsed.entries[i]

    if (!isPlainObject(item)) {
      return `entries[${i}] must be an object.`
    }

    if (item.id !== undefined && (typeof item.id !== 'string' || item.id.trim().length === 0)) {
      return `entries[${i}].id must be a non-empty string when provided.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `entries[${i}].body must be a non-empty string.`
    }

    if (item.body.trim().length > 2000) {
      return `entries[${i}].body must be at most 2000 characters.`
    }

    if (item.state !== undefined && item.state !== 'candidate' && item.state !== 'verified' && item.state !== 'archived') {
      return `entries[${i}].state must be "candidate", "verified", or "archived".`
    }
  }

  return null
}

export function MemoryCard({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/memory`
  const [entries, setEntries] = useState<MemoryEntry[]>([])
  const [query, setQuery] = useState('')
  const [draft, setDraft] = useState('')
  const [editing, setEditing] = useState<MemoryEntry | null>(null)
  const [busy, setBusy] = useState(false)
  const [formError, setFormError] = useState<string | null>(null)
  const [formStatus, setFormStatus] = useState<string | null>(null)
  const [listError, setListError] = useState<string | null>(null)
  const [related, setRelated] = useState<{ key: string; matches: MemoryEntry[] } | null>(null)
  const [version, setVersion] = useState(0)
  const [syncToken, setSyncToken] = useState(0)

  const refresh = useCallback(() => {
    setVersion((v) => v + 1)
    setSyncToken((v) => v + 1)
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    const timer = setTimeout(() => {
      api<MemoryEntry[]>(path + '?q=' + encodeURIComponent(query), { signal: controller.signal })
        .then((next) => {
          setEntries(next)
          setListError(null)
        })
        .catch(() => {
          if (!controller.signal.aborted) {
            setListError('Could not load project memory.')
          }
        })
    }, 150)

    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [path, query, version, externalRefreshKey])

  const findRelated = async (entry: MemoryEntry) => {
    setBusy(true)
    setListError(null)
    setRelated(null)

    try {
      const matches = await api<MemoryEntry[]>(path + '/' + entry.id + '/related?revision=' + entry.revision)
      setRelated({ key: entry.id + '/' + entry.revision, matches })
    } catch {
      setListError('Could not find related entries.')
    } finally {
      setBusy(false)
    }
  }

  const change = async (action: string, entry?: MemoryEntry | null, target?: MemoryEntry) => {
    const isFormAction = action === 'add' || action === 'edit'
    setBusy(true)
    setFormError(null)
    setFormStatus(null)
    setListError(null)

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

      const nextQuery = isFormAction ? '' : query

      if (isFormAction) {
        setEditing(null)
        setDraft('')
        setQuery('')
      }

      const latest = await api<MemoryEntry[]>(path + '?q=' + encodeURIComponent(nextQuery))
      setEntries(latest)
      setSyncToken((v) => v + 1)

      if (isFormAction) {
        setFormStatus('Saved memory candidate (verify before brief injection).')
      }
    } catch (e) {
      const message = e instanceof Error ? e.message : 'Could not update memory.'

      if (isFormAction) {
        setFormError(message)
      } else {
        setListError(message)
      }
    } finally {
      setBusy(false)
    }
  }

  const jsonValue = useMemo<MemoryJson>(
    () => ({
      entries: entries.map((e) => ({
        id: e.id,
        body: e.body,
        state: e.state,
      })),
    }),
    [entries],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as MemoryJson
    const existingById = new Map(entries.map((entry) => [entry.id, entry]))
    const pendingStateAfterAdd: { body: string; state: 'verified' | 'archived' }[] = []

    setBusy(true)
    setFormError(null)
    setFormStatus(null)
    setListError(null)
    setRelated(null)

    try {
      for (const item of payload.entries) {
        const desiredBody = item.body.trim()
        const desiredState = item.state ?? 'candidate'
        const existing = item.id ? existingById.get(item.id) : undefined

        if (!existing) {
          await api(path, {
            method: 'POST',
            body: {
              action: 'add',
              revision: 0,
              body: desiredBody,
            },
          })

          if (desiredState === 'verified' || desiredState === 'archived') {
            pendingStateAfterAdd.push({ body: desiredBody, state: desiredState })
          }

          continue
        }

        let currentRevision = existing.revision
        let currentState = existing.state
        const bodyChanged = existing.body !== desiredBody

        if (bodyChanged) {
          await api(path, {
            method: 'POST',
            body: {
              action: 'edit',
              id: existing.id,
              revision: currentRevision,
              body: desiredBody,
            },
          })
          currentRevision += 1
          currentState = 'candidate'
        }

        if (desiredState !== currentState) {
          if (desiredState === 'verified') {
            await api(path, {
              method: 'POST',
              body: {
                action: 'verify',
                id: existing.id,
                revision: currentRevision,
              },
            })
          } else if (desiredState === 'archived') {
            await api(path, {
              method: 'POST',
              body: {
                action: 'archive',
                id: existing.id,
                revision: currentRevision,
              },
            })
          } else {
            await api(path, {
              method: 'POST',
              body: {
                action: 'edit',
                id: existing.id,
                revision: currentRevision,
                body: desiredBody,
              },
            })
          }
        }
      }

      if (pendingStateAfterAdd.length > 0) {
        const allAfterAdd = await api<MemoryEntry[]>(path + '?q=')

        for (const pending of pendingStateAfterAdd) {
          const match = allAfterAdd.find((entry) => normalizeMemoryBody(entry.body) === normalizeMemoryBody(pending.body))

          if (match && match.state !== pending.state) {
            await api(path, {
              method: 'POST',
              body: {
                action: pending.state === 'verified' ? 'verify' : 'archive',
                id: match.id,
                revision: match.revision,
              },
            })
          }
        }
      }

      const latest = await api<MemoryEntry[]>(path + '?q=' + encodeURIComponent(query))
      setEntries(latest)
      setSyncToken((v) => v + 1)
    } catch (e) {
      await api<MemoryEntry[]>(path + '?q=' + encodeURIComponent(query))
        .then(setEntries)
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
          title="Memory JSON"
          description="Edit JSON directly and apply to update this project."
          value={jsonValue}
          busy={busy}
          syncToken={syncToken + externalRefreshKey}
          validate={validateMemoryJson}
          onApply={applyJson}
        />
      }
    >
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
                    setFormError(null)
                    setFormStatus(null)
                  }}
                >
                  Cancel
                </Button>
              )}
            </div>
            <FormFeedback error={formError} status={formStatus} />
          </div>

          <FormFeedback error={listError} />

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
    </ProjectSettingsSplit>
  )
}
