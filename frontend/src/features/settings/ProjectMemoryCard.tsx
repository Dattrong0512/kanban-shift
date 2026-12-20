import { useCallback, useEffect, useState } from 'react'
import { RefreshCw, Trash2 } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle } from '../../shared/ui'
import { apiErrorMessage } from '../../lib/api'
import { EmbeddingSettings } from '../memory/EmbeddingSettings'
import {
  clearConversationIndex,
  getConversationIndexing,
  setConversationIndexing,
  type ConversationIndexingStatus,
} from '../memory/memoryApi'
import { FormFeedback } from '../../shared/ui/FormFeedback'

/**
 * Settings -> AI agent -> Memory: configuration only (embedding provider, conversation-indexing toggle,
 * and Clear conversation index). Browsing/reviewing Knowledge and Conversations lives in the top-level Memory tab.
 */
export function MemoryCard({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const path = `/api/projects/${encodeURIComponent(projectId)}/memory`
  const [indexing, setIndexing] = useState<ConversationIndexingStatus | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [confirmClear, setConfirmClear] = useState(false)
  const [version, setVersion] = useState(0)

  const refresh = useCallback(() => {
    setVersion((v) => v + 1)
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    getConversationIndexing(projectId, controller.signal)
      .then((next) => {
        if (next && typeof next.enabled === 'boolean') {
          setIndexing(next)
        }

        setError(null)
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load conversation indexing settings.'))
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, version, externalRefreshKey])

  const handleToggleIndexing = async () => {
    const nextEnabled = !(indexing?.enabled ?? true)
    setBusy(true)
    setError(null)
    setStatus(null)

    try {
      const updated = await setConversationIndexing(projectId, nextEnabled)
      setIndexing(updated)
      setStatus(
        updated.enabled
          ? 'Conversation indexing enabled. New redacted turns will be indexed locally.'
          : 'Conversation indexing paused. Existing entries remain readable until cleared.',
      )
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not update conversation indexing setting.'))
    } finally {
      setBusy(false)
    }
  }

  const handleClearIndex = async () => {
    setBusy(true)
    setError(null)
    setStatus(null)

    try {
      await clearConversationIndex(projectId)
      setConfirmClear(false)
      setIndexing((prev) => ({
        enabled: prev?.enabled ?? true,
        conversationCount: 0,
        turnCount: 0,
      }))
      setStatus('Cleared the conversation index for this project.')
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not clear conversation index.'))
    } finally {
      setBusy(false)
    }
  }

  const enabled = indexing?.enabled ?? true

  return (
    <Card as="section" aria-label="Memory" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Memory</CardTitle>
          <p className="text-[13px] text-muted-foreground">
            Configure search embeddings and local conversation indexing. Browse and review knowledge in the Memory tab.
          </p>
        </div>
        <Button variant="secondary" onClick={refresh}>
          <RefreshCw aria-hidden="true" className="size-4" />
          Refresh
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-4 p-4">
        <EmbeddingSettings path={path} refresh={refresh} />

        <section aria-label="Conversation indexing" className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5">
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div className="flex flex-col gap-1">
              <h3 className="text-[13px] font-semibold text-foreground">Conversation indexing</h3>
              <p className="text-[13px] text-muted-foreground">
                Index redacted user prompts, assistant replies, and tool summaries locally for full-text search. Secrets are redacted before writing to SQLite.
              </p>
              {indexing && (
                <p className="font-mono text-[12px] text-muted-foreground">
                  {indexing.conversationCount === 1 ? '1 conversation' : `${indexing.conversationCount} conversations`} ·{' '}
                  {indexing.turnCount === 1 ? '1 turn' : `${indexing.turnCount} turns`} indexed
                </p>
              )}
            </div>

            <button
              type="button"
              role="switch"
              aria-checked={enabled}
              aria-label="Index agent conversations"
              disabled={busy}
              onClick={() => void handleToggleIndexing()}
              className={`inline-flex h-7 w-12 shrink-0 items-center rounded-pill border transition-colors ${
                enabled ? 'border-primary bg-primary justify-end' : 'border-input bg-muted justify-start'
              } px-0.5`}
            >
              <span
                aria-hidden="true"
                className={`size-5 rounded-pill ${enabled ? 'bg-primary-foreground' : 'bg-foreground'}`}
              />
            </button>
          </div>

          <div className="flex flex-wrap items-center gap-2 border-t border-border pt-3">
            {confirmClear ? (
              <>
                <span className="text-[13px] text-foreground">Remove all indexed conversations for this project?</span>
                <Button variant="primary" disabled={busy} onClick={() => void handleClearIndex()}>
                  Confirm clear
                </Button>
                <Button variant="secondary" disabled={busy} onClick={() => setConfirmClear(false)}>
                  Cancel
                </Button>
              </>
            ) : (
              <Button variant="secondary" disabled={busy} onClick={() => setConfirmClear(true)}>
                <Trash2 aria-hidden="true" className="size-4 text-danger" />
                Clear conversation index
              </Button>
            )}
          </div>

          <FormFeedback error={error} status={status} />
        </section>
      </div>
    </Card>
  )
}
