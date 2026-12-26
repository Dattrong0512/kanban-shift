import { useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, Loader2, RefreshCw, Sparkles, Terminal } from 'lucide-react'
import { apiErrorMessage } from '../../../lib/api'
import { AnsiText } from '../../../shared/ui/AnsiText'
import { Button } from '../../../shared/ui/Button'
import { CalmError } from '../../../shared/ui/CalmError'
import { getCheckLog, rerunFailedChecks, type CheckLogResponse } from './prApi'

export interface CheckLogProps {
  ticketId: string
  checkoutId: string
  checkId: string
  onFixWithAi?: (payload: { name: string; text: string }) => void
  onRerun?: () => void
  className?: string
}

export function CheckLog({
  ticketId,
  checkoutId,
  checkId,
  onFixWithAi,
  onRerun,
  className,
}: CheckLogProps) {
  const [log, setLog] = useState<CheckLogResponse | null>(null)
  const [resolvedKey, setResolvedKey] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [rerunning, setRerunning] = useState(false)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)

  const key = `${ticketId}:${checkoutId}:${checkId}`

  useEffect(() => {
    const controller = new AbortController()

    void getCheckLog(ticketId, checkoutId, checkId, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) {
          setLog(data)
          setError(null)
          setResolvedKey(key)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load check log.'))
          setResolvedKey(key)
        }
      })

    return () => controller.abort()
  }, [checkId, checkoutId, key, ticketId])

  const handleRerun = async () => {
    setRerunning(true)
    setError(null)
    setStatusMessage(null)

    try {
      await rerunFailedChecks(ticketId, checkoutId)
      setStatusMessage('Re-run requested for failed jobs.')
      onRerun?.()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not re-run failed jobs.'))
    } finally {
      setRerunning(false)
    }
  }

  const handleFixWithAi = () => {
    if (!log) {
      return
    }

    if (onFixWithAi) {
      onFixWithAi({ name: log.name, text: log.text })
      return
    }

    const draft = `Fix the failed CI check "${log.name}":\n\n\`\`\`\n${log.text.slice(-4000)}\n\`\`\``
    window.dispatchEvent(new CustomEvent('kanbanshift:chat-draft', { detail: { ticketId, text: draft } }))
    setStatusMessage('Check log added to chat input.')
  }

  const loading = resolvedKey !== key

  return (
    <section aria-label="Check log" className={`flex flex-col gap-2 rounded-card border border-border bg-card p-3 ${className ?? ''}`}>
      <header className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
          <Terminal aria-hidden="true" className="size-4 text-primary" />
          <span>{log?.name ?? 'Check log'}</span>
        </h3>

        <div className="flex flex-wrap items-center gap-1.5">
          <Button
            variant="secondary"
            disabled={rerunning}
            onClick={() => void handleRerun()}
            className="h-7 px-2.5 text-meta"
          >
            <RefreshCw
              aria-hidden="true"
              className={`size-3.5 ${rerunning ? 'animate-spin motion-reduce:animate-none' : ''}`}
            />
            <span>Re-run failed jobs</span>
          </Button>
          <Button
            variant="primary"
            disabled={!log}
            onClick={handleFixWithAi}
            className="h-7 px-2.5 text-meta"
          >
            <Sparkles aria-hidden="true" className="size-3.5" />
            <span>Fix with AI</span>
          </Button>
        </div>
      </header>

      {statusMessage && (
        <p role="status" className="flex items-center gap-1.5 text-meta text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{statusMessage}</span>
        </p>
      )}

      {error && <CalmError message={error} />}

      {loading ? (
        <div role="status" className="flex items-center gap-2 p-4 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading check log…</span>
        </div>
      ) : log ? (
        <>
          {log.truncated && (
            <p className="flex items-center gap-1.5 rounded-control border border-warning/35 bg-tint-amber px-2.5 py-1.5 text-meta text-foreground">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>Log was truncated. Showing the available excerpt.</span>
            </p>
          )}
          <pre className="max-h-96 overflow-auto whitespace-pre-wrap break-words rounded-control border border-border bg-surface p-3 font-mono text-code text-foreground">
            {log.text ? <AnsiText text={log.text} /> : 'No log output available.'}
          </pre>
        </>
      ) : null}
    </section>
  )
}
