import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { AlertTriangle, CheckCircle2, Loader2, SlidersHorizontal } from 'lucide-react'
import { Button, FIELD_INPUT_CLASS, Field, InlineCodeText } from '../../components'
import { apiErrorMessage } from '../../lib/api'
import { CONCURRENCY_BOUNDS, getConcurrencyLimits, updateConcurrencyLimits } from '../../lib/concurrency'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

const EVENTS = ['ConcurrencyLimitsChanged'] as const

function parseLimitField(raw: string, label: string, min: number, max: number): { value: number | null; error: string | null } {
  const trimmed = raw.trim()

  if (!/^\d+$/.test(trimmed)) {
    return { value: null, error: `${label} must be a whole number between ${min} and ${max}.` }
  }

  const parsed = Number.parseInt(trimmed, 10)

  if (!Number.isInteger(parsed) || parsed < min || parsed > max) {
    return { value: null, error: `${label} must be between ${min} and ${max}.` }
  }

  return { value: parsed, error: null }
}

export interface ConcurrencyLimitsCardProps {
  realtime?: Realtime | null
}

/**
 * Settings -> Providers card for live parallel-agent limits (D5, D17).
 * Changes persist to `app_settings` and immediately re-evaluate queued sessions and terminals.
 */
export function ConcurrencyLimitsCard({ realtime = null }: ConcurrencyLimitsCardProps) {
  const [maxAgentsInput, setMaxAgentsInput] = useState(String(CONCURRENCY_BOUNDS.defaultConcurrentAgents))
  const [perSubInput, setPerSubInput] = useState(String(CONCURRENCY_BOUNDS.defaultPerSubscription))
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [agentsError, setAgentsError] = useState<string | null>(null)
  const [perSubError, setPerSubError] = useState<string | null>(null)
  const [apiError, setApiError] = useState<string | null>(null)
  const [savedNote, setSavedNote] = useState<string | null>(null)

  const load = useCallback(() => {
    getConcurrencyLimits()
      .then((limits) => {
        setMaxAgentsInput(String(limits.maxConcurrentAgents))
        setPerSubInput(String(limits.maxPerSubscription))
        setApiError(null)
      })
      .catch((err: unknown) => {
        setApiError(apiErrorMessage(err, 'Could not load parallel agent limits.'))
      })
      .finally(() => {
        setLoading(false)
      })
  }, [])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, EVENTS, null, load)

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault()
    setSavedNote(null)
    setApiError(null)

    const agentsCheck = parseLimitField(
      maxAgentsInput,
      'Agents at once',
      CONCURRENCY_BOUNDS.minConcurrentAgents,
      CONCURRENCY_BOUNDS.maxConcurrentAgents,
    )
    const subCheck = parseLimitField(
      perSubInput,
      'Per subscription',
      CONCURRENCY_BOUNDS.minPerSubscription,
      CONCURRENCY_BOUNDS.maxPerSubscription,
    )

    setAgentsError(agentsCheck.error)
    setPerSubError(subCheck.error)

    if (agentsCheck.value === null || subCheck.value === null) {
      return
    }

    setSaving(true)

    try {
      const updated = await updateConcurrencyLimits({
        maxConcurrentAgents: agentsCheck.value,
        maxPerSubscription: subCheck.value,
      })
      setMaxAgentsInput(String(updated.maxConcurrentAgents))
      setPerSubInput(String(updated.maxPerSubscription))
      setSavedNote('Limits saved and applied immediately.')
    } catch (err) {
      setApiError(apiErrorMessage(err, 'Could not save parallel agent limits.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <section aria-label="Parallel agents" className="min-w-0 rounded-card border border-border bg-surface">
      <div className="flex flex-wrap items-center gap-2 border-b border-border px-3 py-2">
        <SlidersHorizontal aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        <h2 className="text-[14px] font-semibold text-foreground">Parallel agents</h2>
      </div>

      <form onSubmit={(e) => void handleSubmit(e)} noValidate aria-label="Parallel agent limits" className="flex flex-col gap-4 p-4">
        <p className="text-[13px] text-muted-foreground">
          Control how many structured agent sessions and interactive terminals run at the same time. Increasing a limit starts waiting agents immediately.
        </p>

        <div className="grid gap-4 sm:grid-cols-2">
          <Field
            id="concurrency-agents-at-once"
            label="Agents at once"
            hint={`Default ${CONCURRENCY_BOUNDS.defaultConcurrentAgents} (range ${CONCURRENCY_BOUNDS.minConcurrentAgents}–${CONCURRENCY_BOUNDS.maxConcurrentAgents}).`}
            error={agentsError}
          >
            <input
              type="number"
              inputMode="numeric"
              min={CONCURRENCY_BOUNDS.minConcurrentAgents}
              max={CONCURRENCY_BOUNDS.maxConcurrentAgents}
              step={1}
              className={FIELD_INPUT_CLASS}
              value={maxAgentsInput}
              disabled={loading || saving}
              onChange={(e) => {
                setMaxAgentsInput(e.target.value)
                setAgentsError(null)
                setSavedNote(null)
              }}
            />
          </Field>

          <Field
            id="concurrency-per-subscription"
            label="Per subscription"
            hint={`Default ${CONCURRENCY_BOUNDS.defaultPerSubscription} (range ${CONCURRENCY_BOUNDS.minPerSubscription}–${CONCURRENCY_BOUNDS.maxPerSubscription}).`}
            error={perSubError}
          >
            <input
              type="number"
              inputMode="numeric"
              min={CONCURRENCY_BOUNDS.minPerSubscription}
              max={CONCURRENCY_BOUNDS.maxPerSubscription}
              step={1}
              className={FIELD_INPUT_CLASS}
              value={perSubInput}
              disabled={loading || saving}
              onChange={(e) => {
                setPerSubInput(e.target.value)
                setPerSubError(null)
                setSavedNote(null)
              }}
            />
          </Field>
        </div>

        <div className="flex flex-wrap items-center gap-3">
          <Button type="submit" variant="primary" disabled={loading || saving}>
            {saving && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
            {saving ? 'Saving…' : 'Save limits'}
          </Button>

          {savedNote && (
            <p role="status" className="inline-flex items-center gap-1.5 text-[13px] text-success">
              <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
              <span>{savedNote}</span>
            </p>
          )}

          {apiError && (
            <p role="alert" className="inline-flex items-center gap-1.5 text-[13px] text-danger">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
              <InlineCodeText text={apiError} />
            </p>
          )}
        </div>
      </form>
    </section>
  )
}
