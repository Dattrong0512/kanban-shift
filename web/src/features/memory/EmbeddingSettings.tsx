import { useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, XCircle } from 'lucide-react'
import { Button, FIELD_INPUT_CLASS } from '../../components'
import { api } from '../../lib/api'

interface Profile {
  provider: string
  endpoint: string | null
  model: string
}

interface StatusMessage {
  kind: 'saved' | 'error'
  text: string
}

export function EmbeddingSettings({ path, refresh }: { path: string; refresh: () => void }) {
  const url = path + '/embeddings'
  const [profile, setProfile] = useState<Profile | null>(null)
  const [key, setKey] = useState('')
  const [status, setStatus] = useState<StatusMessage | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    api<Profile>(url)
      .then(setProfile)
      .catch(() => setStatus({ kind: 'error', text: 'Could not read embedding settings.' }))
  }, [url])

  const save = async () => {
    setBusy(true)
    setStatus(null)

    try {
      const saved = await api<Profile>(url, { method: 'PUT', body: { ...profile, key } })
      setProfile(saved)
      setStatus({ kind: 'saved', text: 'Saved. Text search remains available if embeddings fail.' })
      refresh()
    } catch (e) {
      setStatus({ kind: 'error', text: e instanceof Error ? e.message : 'Could not configure embeddings.' })
    } finally {
      setKey('')
      setBusy(false)
    }
  }

  return (
    <details className="rounded-card border border-border bg-surface p-3.5">
      <summary className="cursor-pointer text-[13px] font-semibold text-muted-foreground">Search settings</summary>
      {profile && (
        <fieldset disabled={busy} className="mt-3 flex flex-col gap-2.5">
          <select
            className={FIELD_INPUT_CLASS}
            aria-label="Embedding provider"
            value={profile.provider}
            onChange={(e) => {
              setKey('')
              setStatus(null)
              setProfile({ provider: e.target.value, endpoint: '', model: '' })
            }}
          >
            <option value="none">Text search only</option>
            <option value="local">Local · Model2Vec multilingual</option>
            <option value="openai">OpenAI-compatible endpoint</option>
          </select>
          {profile.provider === 'local' && (
            <p className="text-[13px] text-muted-foreground">Downloads 531 MB on first use. Queries and memories stay on this computer.</p>
          )}
          {profile.provider === 'openai' && (
            <>
              <p className="flex items-start gap-1.5 text-[13px] text-warning">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                <span>This endpoint receives search text, ticket titles, descriptions and verified memories. Usage may incur charges.</span>
              </p>
              <p className="text-[13px] text-muted-foreground">
                For multilingual E5 or larger local transformers, point this loopback endpoint at local Ollama or LM Studio (for example{' '}
                <code className="font-mono">http://127.0.0.1:11434/v1/embeddings</code>).
              </p>
              <input
                aria-label="Embeddings endpoint"
                className={FIELD_INPUT_CLASS}
                value={profile.endpoint ?? ''}
                placeholder="https://…/v1/embeddings"
                onChange={(e) => setProfile({ ...profile, endpoint: e.target.value })}
              />
              <input
                aria-label="Embedding model"
                className={FIELD_INPUT_CLASS}
                value={profile.model}
                placeholder="Model"
                onChange={(e) => setProfile({ ...profile, model: e.target.value })}
              />
              <input
                aria-label="Embedding key"
                type="password"
                autoComplete="off"
                className={FIELD_INPUT_CLASS}
                value={key}
                placeholder="API key (blank clears the stored key)"
                onChange={(e) => setKey(e.target.value)}
              />
            </>
          )}
          <Button variant="primary" className="self-start" onClick={() => void save()}>
            {busy
              ? 'Configuring…'
              : profile.provider === 'local'
                ? 'Install and enable local search'
                : profile.provider === 'openai'
                  ? 'Allow sending data and save'
                  : 'Save settings'}
          </Button>
        </fieldset>
      )}
      {status?.kind === 'saved' && (
        <p role="status" className="mt-2.5 flex items-center gap-1.5 text-[13px] text-success">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
          <span>{status.text}</span>
        </p>
      )}
      {status?.kind === 'error' && (
        <p role="alert" className="mt-2.5 flex items-center gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{status.text}</span>
        </p>
      )}
    </details>
  )
}
