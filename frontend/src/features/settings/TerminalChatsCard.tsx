import { useEffect, useState } from 'react'
import { api, apiErrorMessage } from '../../lib/api'
import { Card, CardHeader, CardTitle } from '../../shared/ui'

const PATH = '/api/settings/terminal-chats'

/** D42: one switch for all tickets. An open chat changes with its next session. */
export function TerminalChatsCard() {
  const [enabled, setEnabled] = useState<boolean | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    const controller = new AbortController()
    api<{ enabled?: boolean } | null>(PATH, { signal: controller.signal }).then(
      (data) => setEnabled(data?.enabled ?? true),
      (err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load this setting.'))
        }
      },
    )
    return () => controller.abort()
  }, [])

  const toggle = () => {
    const next = !enabled
    setSaving(true)
    setError(null)
    api<{ enabled: boolean }>(PATH, { method: 'PUT', body: { enabled: next } })
      .then(
        () => setEnabled(next),
        (err: unknown) => setError(apiErrorMessage(err, 'Could not save this setting.')),
      )
      .finally(() => setSaving(false))
  }

  return (
    <Card as="section" aria-label="Chat" padding="none">
      <CardHeader>
        <CardTitle serif>Chat</CardTitle>
      </CardHeader>
      <div className="flex items-start justify-between gap-4 p-4">
        <div className="flex flex-col gap-1">
          <h3 className="text-ui font-medium text-foreground">Run chats in a terminal</h3>
          <p className="text-ui text-muted-foreground">
            Claude Code and Codex use one process for Chat and Terminal, so you can switch between them at any time. A change applies to the next chat session.
          </p>
          {error && (
            <p role="alert" className="text-meta text-danger">
              {error}
            </p>
          )}
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={enabled === true}
          aria-label="Run chats in a terminal"
          disabled={enabled === null || saving}
          onClick={toggle}
          className={`inline-flex h-7 w-12 shrink-0 cursor-pointer items-center rounded-control border px-0.5 transition-colors disabled:cursor-not-allowed disabled:opacity-50 ${
            enabled ? 'justify-end border-primary bg-primary' : 'justify-start border-field bg-muted'
          }`}
        >
          <span aria-hidden="true" className={`size-5 rounded-pill ${enabled ? 'bg-primary-foreground' : 'bg-foreground'}`} />
        </button>
      </div>
    </Card>
  )
}
